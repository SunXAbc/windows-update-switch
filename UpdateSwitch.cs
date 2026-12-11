using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WindowsUpdateSwitch
{
    internal enum UpdateState { Default, Enabled, Disabled, Unknown }

    internal interface IUpdatePolicy
    {
        UpdateState Read();
        void SetEnabled(bool enabled);
    }

    internal sealed class RegistryUpdatePolicy : IUpdatePolicy
    {
        internal const string WindowsUpdatePath = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
        private const string ValueName = "NoAutoUpdate";
        private readonly RegistryHive hive;
        private readonly string subKey;
        private readonly bool machineWide;
        private static readonly RegistryView View = Environment.Is64BitOperatingSystem
            ? RegistryView.Registry64 : RegistryView.Registry32;

        internal RegistryUpdatePolicy(RegistryHive hive, string subKey)
        {
            if (hive != RegistryHive.LocalMachine && hive != RegistryHive.CurrentUser)
                throw new ArgumentOutOfRangeException("hive");
            this.hive = hive;
            this.subKey = subKey;
            machineWide = hive == RegistryHive.LocalMachine;
        }

        public UpdateState Read()
        {
            using (RegistryKey root = RegistryKey.OpenBaseKey(hive, View))
            using (RegistryKey key = root.OpenSubKey(subKey))
            {
                if (key == null) return UpdateState.Default;
                object value = key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (value == null) return UpdateState.Default;
                if (!(value is int) || key.GetValueKind(ValueName) != RegistryValueKind.DWord)
                    return UpdateState.Unknown;
                if ((int)value == 0) return UpdateState.Enabled;
                if ((int)value == 1) return UpdateState.Disabled;
                return UpdateState.Unknown;
            }
        }

        public void SetEnabled(bool enabled)
        {
            string root = machineWide ? "HKLM" : "HKCU";
            string systemDirectory = Environment.SystemDirectory;
            ProcessStartInfo command = new ProcessStartInfo
            {
                FileName = Path.Combine(systemDirectory, "reg.exe"),
                WorkingDirectory = systemDirectory,
                Arguments = "add \"" + root + "\\" + subKey + "\" /v " + ValueName
                    + " /t REG_DWORD /d " + (enabled ? "0" : "1") + " /f"
                    + (Environment.Is64BitOperatingSystem ? " /reg:64" : ""),
                UseShellExecute = machineWide,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = !machineWide
            };
            if (machineWide)
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                        command.Verb = "runas";
                }
            }
            using (Process process = Process.Start(command))
            {
                if (process == null) throw new InvalidOperationException("无法启动注册表工具。");
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("注册表工具返回错误 " + process.ExitCode + "。");
            }
            if (Read() != (enabled ? UpdateState.Enabled : UpdateState.Disabled))
                throw new InvalidOperationException("写入后的状态不一致，可能被系统策略覆盖。");
        }
    }

    internal interface IOneDriveStartup
    {
        bool IsEnabled();
        bool IsRunning();
        void QuitAndDisable();
        void EnableStartup();
    }

    internal sealed class OneDriveStartup : IOneDriveStartup
    {
        private const string Entry = "OneDrive";
        private readonly string runKey;
        private readonly Func<string> findExecutable;
        private readonly Func<bool> isRunning;
        private readonly Action quit;

        internal static IOneDriveStartup ForCurrentUser()
        {
            return new OneDriveStartup(@"Software\Microsoft\Windows\CurrentVersion\Run",
                FindExecutable, RunningInThisSession, QuitNormally);
        }

        internal OneDriveStartup(string runKey, Func<string> findExecutable, Func<bool> isRunning, Action quit)
        {
            this.runKey = runKey;
            this.findExecutable = findExecutable;
            this.isRunning = isRunning;
            this.quit = quit;
        }

        public bool IsEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(runKey))
                return key != null && key.GetValue(Entry) != null;
        }

        public bool IsRunning() { return isRunning(); }

        public void QuitAndDisable()
        {
            // Ask OneDrive to exit normally before changing the startup entry.
            // If normal shutdown fails, leave startup unchanged and report the failure.
            quit();
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(runKey, true))
            {
                if (key != null) key.DeleteValue(Entry, false);
            }
            if (IsEnabled()) throw new InvalidOperationException("OneDrive 自启项未能移除。");
        }

        public void EnableStartup()
        {
            if (IsEnabled()) return;
            string exe = findExecutable();
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(runKey))
                key.SetValue(Entry, "\"" + exe + "\" /background", RegistryValueKind.String);
            if (!IsEnabled()) throw new InvalidOperationException("OneDrive 自启项未能恢复。");
        }

        private static string FindExecutable()
        {
            string[] roots = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\OneDrive"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive")
            };
            foreach (string root in roots)
            {
                if (!Path.IsPathRooted(root)) continue;
                string file = Path.Combine(root, "OneDrive.exe");
                if (File.Exists(file) &&
                    string.Equals(FileVersionInfo.GetVersionInfo(file).ProductName, "Microsoft OneDrive",
                        StringComparison.OrdinalIgnoreCase))
                    return file;
            }
            throw new FileNotFoundException("找不到已安装的 Microsoft OneDrive。");
        }

        private static bool RunningInThisSession()
        {
            int session;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            Process[] processes = Process.GetProcessesByName("OneDrive");
            try
            {
                foreach (Process process in processes)
                {
                    if (process.HasExited) continue;
                    try { if (process.SessionId == session) return true; }
                    catch (InvalidOperationException) { /* Process exited during enumeration. */ }
                }
                return false;
            }
            finally { foreach (Process process in processes) process.Dispose(); }
        }

        private static void QuitNormally()
        {
            if (!RunningInThisSession()) return;
            using (Process helper = Process.Start(new ProcessStartInfo
            {
                FileName = FindExecutable(),
                Arguments = "/shutdown",
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
                if (helper == null || !helper.WaitForExit(8000) || helper.ExitCode != 0)
                    throw new InvalidOperationException("未能正常退出 OneDrive；未移除自启项。");
            }
            var watch = Stopwatch.StartNew();
            while (RunningInThisSession())
            {
                if (watch.ElapsedMilliseconds >= 5000)
                    throw new InvalidOperationException("OneDrive 仍在运行；未移除自启项。");
                System.Threading.Thread.Sleep(150);
            }
        }
    }


    internal sealed class SwitchForm : Form
    {
        private readonly IUpdatePolicy policy;
        private readonly IOneDriveStartup oneDrive;
        private readonly Label oneDriveStatus;
        private Icon windowIcon;
        private readonly Button quitOneDrive;
        private readonly Button enableOneDrive;
        private bool oneDriveBusy;
        private readonly Button enableButton;
        private readonly Button disableButton;
        private readonly Label statusLabel;
        private readonly Timer timer;
        private UpdateState currentState = UpdateState.Unknown;
        private bool busy;

        internal SwitchForm(IUpdatePolicy policy, IOneDriveStartup oneDrive)
        {
            this.policy = policy;
            this.oneDrive = oneDrive;
            Text = "更新开关";
            using (Stream artwork = typeof(SwitchForm).Assembly.GetManifestResourceStream("UpdateSwitch.ico"))
            {
                if (artwork != null)
                {
                    using (var loaded = new Icon(artwork)) windowIcon = (Icon)loaded.Clone();
                    Icon = windowIcon;
                }
            }
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleMode = AutoScaleMode.Font;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            ClientSize = new Size(400, 235);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(15, 10, 15, 12),
                ColumnCount = 2,
                RowCount = 4
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 26F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 24F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 26F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 24F));
            statusLabel = new Label
            {
                Name = "UpdateStatus",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                AccessibleName = "当前状态"
            };
            layout.Controls.Add(statusLabel, 0, 0);
            layout.SetColumnSpan(statusLabel, 2);

            enableButton = AddButton(layout, 0, "EnableUpdates", "开启更新");
            disableButton = AddButton(layout, 1, "DisableUpdates", "关闭更新");
            enableButton.Click += async delegate { await ApplyAsync(true); };
            disableButton.Click += async delegate { await ApplyAsync(false); };
            oneDriveStatus = new Label
            {
                Name = "OneDriveStatus",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                AccessibleName = "OneDrive 当前状态"
            };
            layout.Controls.Add(oneDriveStatus, 0, 2);
            layout.SetColumnSpan(oneDriveStatus, 2);
            quitOneDrive = AddButton(layout, 0, "QuitOneDrive", "退出并禁止自启", 3);
            enableOneDrive = AddButton(layout, 1, "EnableOneDrive", "恢复 OneDrive 自启", 3);
            quitOneDrive.Click += async delegate { await ApplyOneDriveAsync(false); };
            enableOneDrive.Click += async delegate { await ApplyOneDriveAsync(true); };

            Controls.Add(layout);

            timer = new Timer { Interval = 1500 };
            timer.Tick += delegate { if (!busy) RefreshStatus(); if (!oneDriveBusy) RefreshOneDrive(); };
            Shown += delegate { RefreshStatus(); RefreshOneDrive(); timer.Start(); };
            RefreshStatus();
            RefreshOneDrive();
        }

        private static Button AddButton(TableLayoutPanel parent, int col, string name, string text, int row = 1)
        {
            var button = new Button { Name = name, Text = text, Dock = DockStyle.Fill, Margin = new Padding(5) };
            parent.Controls.Add(button, col, row);
            return button;
        }

        private void RefreshStatus()
        {
            string description;
            try
            {
                currentState = policy.Read();
                switch (currentState)
                {
                    case UpdateState.Enabled: description = "已开启"; break;
                    case UpdateState.Disabled: description = "已关闭"; break;
                    case UpdateState.Default: description = "开启（系统默认）"; break;
                    default: description = "无法识别的策略值"; break;
                }
            }
            catch (Exception)
            {
                currentState = UpdateState.Unknown;
                description = "无法读取";
            }
            string text = "当前状态：" + description;
            if (statusLabel.Text != text) statusLabel.Text = text;
        }

        private async Task ApplyAsync(bool enabled)
        {
            if (busy) return;
            RefreshStatus();
            if (currentState == (enabled ? UpdateState.Enabled : UpdateState.Disabled)) return;
            busy = true;
            enableButton.Enabled = disableButton.Enabled = false;
            statusLabel.Text = "当前状态：正在应用…";
            string error = null;
            try
            {
                await Task.Run(() => policy.SetEnabled(enabled));
            }
            catch (Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) error = ex.Message;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                busy = false;
                if (!IsDisposed && !Disposing)
                {
                    RefreshStatus();
                    enableButton.Enabled = disableButton.Enabled = true;
                }
            }
            if (error != null && !IsDisposed && !Disposing)
                MessageBox.Show(this, "未能更改自动更新状态。" + Environment.NewLine + error,
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void RefreshOneDrive()
        {
            string text;
            try
            {
                text = "OneDrive：" + (oneDrive.IsRunning() ? "运行中" : "已退出")
                    + "｜" + (oneDrive.IsEnabled() ? "已登记自启" : "未登记自启");
            }
            catch (Exception)
            {
                text = "OneDrive：无法读取状态";
            }
            if (oneDriveStatus.Text != text) oneDriveStatus.Text = text;
        }

        private async Task ApplyOneDriveAsync(bool enabled)
        {
            if (oneDriveBusy) return;
            oneDriveBusy = true;
            enableOneDrive.Enabled = quitOneDrive.Enabled = false;
            oneDriveStatus.Text = "OneDrive：正在应用…";
            string error = null;
            try
            {
                await Task.Run(() =>
                {
                    if (enabled) oneDrive.EnableStartup();
                    else oneDrive.QuitAndDisable();
                });
            }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                oneDriveBusy = false;
                if (!IsDisposed && !Disposing)
                {
                    RefreshOneDrive();
                    enableOneDrive.Enabled = quitOneDrive.Enabled = true;
                }
            }
            if (error != null && !IsDisposed && !Disposing)
                MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }


        protected override void Dispose(bool disposing)
        {
            if (disposing && timer != null) timer.Dispose();
            base.Dispose(disposing);
            if (disposing && windowIcon != null)
            {
                windowIcon.Dispose();
                windowIcon = null;
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SwitchForm(
                new RegistryUpdatePolicy(RegistryHive.LocalMachine, RegistryUpdatePolicy.WindowsUpdatePath),
                OneDriveStartup.ForCurrentUser()));
        }
    }
}
