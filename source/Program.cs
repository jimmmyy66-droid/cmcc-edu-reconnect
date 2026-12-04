using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Forms;
using System.Threading;

namespace CampusReconnect
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--watch")
            {
                using (var mutex = new Mutex(false, @"Local\CmccEduWatch-" + LocalState.Sid))
                {
                    try { if (!mutex.WaitOne(0)) return 0; }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        LocalState.Report(Watcher.Check(true, false));
                        return 0;
                    }
                    catch (CryptographicException)
                    {
                        LocalState.Report("account_unreadable");
                        return 1;
                    }
                    catch (Exception error)
                    {
                        try { LocalState.Report("error " + error.GetType().Name); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        return 1;
                    }
                    finally { mutex.ReleaseMutex(); }
                }
            }
            if (args.Length == 1 && (args[0] == "--check" || args[0] == "--portal-check"))
            {
                try
                {
                    Console.WriteLine(Watcher.Check(false, args[0] == "--portal-check"));
                    return 0;
                }
                catch (Exception error)
                {
                    Console.WriteLine("error " + error.GetType().Name);
                    return 1;
                }
            }
            if (args.Length != 0)
                return 2;

            using (var mutex = new Mutex(false, @"Local\CmccEduSetup-" + LocalState.Sid))
            {
                try
                {
                    if (!mutex.WaitOne(0))
                        return 0;
                }
                catch (AbandonedMutexException) { }
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new SetupForm());
                    return 0;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    internal sealed class SetupForm : Form
    {
        private static readonly Dictionary<string, string> StatusText = new Dictionary<string, string> {
            {"waiting_wifi", "等待连接 CMCC-EDU 并取得 IPv4 地址"},
            {"online", "校园网已联网"},
            {"offline", "联网检测失败，未发现校园网认证请求"},
            {"other_portal", "网页跳转与本校认证入口不匹配"},
            {"portal_unavailable", "本校认证页暂时无法验证"},
            {"account_missing", "尚未在这台电脑保存校园网账号"},
            {"account_unreadable", "请重新输入并保存校园网账号"},
            {"http_consent_needed", "认证页使用 HTTP，请在窗口中选择是否允许"},
            {"manual_login_needed", "两次尝试后仍未确认联网，请手动登录或更新账号"},
            {"waiting_to_retry", "上一次未确认联网，等待下一次重试"},
            {"login_restored", "自动提交后已恢复联网"},
            {"login_unverified", "已尝试登录，尚未确认联网"}
        };
        private readonly TextBox account = new TextBox();
        private readonly TextBox password = new TextBox();
        private readonly CheckBox allowHttp = new CheckBox();
        private readonly Label status = new Label();
        private readonly Label message = new Label();
        private readonly Button save = new Button();
        private readonly Button start = new Button();
        private readonly Button stop = new Button();
        private readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();

        internal SetupForm()
        {
            Text = "CMCC-EDU 校园网自动重连";
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(550, 322);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            AddLabel("请先连接 CMCC-EDU，并在 Windows 的 Wi-Fi 设置中勾选「自动连接」。", 16, 16, 510, 27);
            AddLabel("校园网账号", 16, 59, 103, 22);
            account.SetBounds(120, 55, 405, 24);
            account.TabIndex = 0;
            account.MaxLength = 256;
            AddLabel("校园网密码", 16, 94, 103, 22);
            password.SetBounds(120, 90, 405, 24);
            password.TabIndex = 1;
            password.MaxLength = 512;
            password.UseSystemPasswordChar = true;
            allowHttp.SetBounds(16, 129, 509, 24);
            allowHttp.TabIndex = 2;
            allowHttp.Text = "允许通过学校的 HTTP 认证页自动登录";
            AddLabel("此选项会允许通过未加密的连接发送账号和密码。", 38, 154, 487, 23);

            ConfigureButton(save, "保存并启用", 16, delegate { SaveAndEnable(); });
            ConfigureButton(start, "用已存账号启用", 157, delegate { Act(Enable, "后台已启用。"); });
            ConfigureButton(stop, "暂停后台", 298, delegate { Act(ScheduledChecks.Stop, "后台已暂停。"); });
            save.TabIndex = 3;
            start.TabIndex = 4;
            stop.TabIndex = 5;
            status.SetBounds(16, 230, 513, 54);
            message.SetBounds(16, 287, 510, 29);
            Controls.AddRange(new Control[] { account, password, allowHttp, save, start, stop, status, message });

            if (File.Exists(LocalState.AccountFile))
            {
                try
                {
                    var saved = LocalState.ReadAccount();
                    if (saved != null)
                    {
                        account.Text = saved.Name;
                        allowHttp.Checked = saved.AllowHttp;
                    }
                }
                catch (CryptographicException) { message.Text = "请重新输入账号和密码。"; }
                catch (IOException) { message.Text = "请重新输入账号和密码。"; }
            }

            account.TextChanged += delegate { UpdateSaveButton(); };
            password.TextChanged += delegate { UpdateSaveButton(); };
            UpdateSaveButton();
            AcceptButton = save;
            ActiveControl = account;
            refresh.Interval = 5000;
            refresh.Tick += delegate { RefreshStatus(); };
            FormClosed += delegate { refresh.Dispose(); };
            RefreshStatus();
            refresh.Start();
        }

        private void AddLabel(string text, int x, int y, int width, int height)
        {
            var label = new Label { Text = text };
            label.SetBounds(x, y, width, height);
            Controls.Add(label);
        }

        private static void ConfigureButton(Button button, string text, int x, Action action)
        {
            button.Text = text;
            button.SetBounds(x, 184, 130, 32);
            button.Click += delegate { action(); };
        }

        private void UpdateSaveButton()
        {
            save.Enabled = !String.IsNullOrWhiteSpace(account.Text) && password.TextLength > 0;
        }

        private void SaveAndEnable()
        {
            Act(delegate
            {
                LocalState.SaveAccount(account.Text.Trim(), password.Text, allowHttp.Checked);
                password.Clear();
                Enable();
            }, "账号已保存，后台已启用。");
        }

        private static void Enable()
        {
            if (!File.Exists(LocalState.AccountFile))
                throw new InvalidOperationException();
            ScheduledChecks.Enable(Application.ExecutablePath);
        }

        private void Act(Action action, string success)
        {
            try
            {
                action();
                message.Text = success;
            }
            catch (Exception error)
            {
                message.Text = "操作未完成（" + error.GetType().Name + " / " +
                    error.HResult.ToString("X8") + "）";
            }
            RefreshStatus();
        }

        private void RefreshStatus()
        {
            bool enabled;
            try { enabled = ScheduledChecks.Enabled(); }
            catch (Exception)
            {
                status.Text = "无法读取 Windows 计划任务状态。";
                stop.Enabled = true;
                return;
            }

            stop.Enabled = enabled;
            start.Enabled = File.Exists(LocalState.AccountFile);
            status.Text = enabled ? "后台已启用" : "后台未启用";
            var latest = LocalState.ReadStatus();
            if (latest.Length < 2)
                return;
            string description;
            if (!StatusText.TryGetValue(latest[1], out description))
                description = latest[1].StartsWith("error ", StringComparison.Ordinal)
                    ? "检查失败（" + latest[1].Substring(6) + "）" : "等待下一次检查";
            status.Text += "\r\n" + latest[0] + "  " + description;
        }
    }
}
