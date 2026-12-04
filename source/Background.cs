using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace CampusReconnect
{
    internal sealed class CampusAccount
    {
        internal string Name;
        internal string Password;
        internal bool AllowHttp;
        internal string Version;
    }

    internal static class LocalState
    {
        internal static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CMCC-EDU");
        internal static readonly string InstalledExe = Path.Combine(Folder, "CMCC-EDU.exe");
        internal static readonly string AccountFile = Path.Combine(Folder, "account.dat");
        private static readonly string AttemptFile = Path.Combine(Folder, "attempts.txt");
        private static readonly string StatusFile = Path.Combine(Folder, "status.txt");
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        internal static readonly string Sid = WindowsIdentity.GetCurrent().User.Value;

        internal static void Replace(string file, byte[] data)
        {
            Directory.CreateDirectory(Folder);
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(file))
                    File.Replace(temporary, file, null);
                else
                    File.Move(temporary, file);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        internal static void SaveAccount(string name, string password, bool allowHttp)
        {
            using (var bytes = new MemoryStream())
            using (var output = new BinaryWriter(bytes, Utf8))
            {
                output.Write(Guid.NewGuid().ToString("N"));
                output.Write(name);
                output.Write(password);
                output.Write(allowHttp);
                output.Flush();
                byte[] clear = bytes.ToArray();
                try
                {
                    Replace(AccountFile, ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser));
                }
                finally { Array.Clear(clear, 0, clear.Length); }
            }
        }

        internal static CampusAccount ReadAccount()
        {
            if (!File.Exists(AccountFile))
                return null;
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(AccountFile), null, DataProtectionScope.CurrentUser);
            try
            {
                using (var input = new BinaryReader(new MemoryStream(clear), Utf8))
                    return new CampusAccount { Version = input.ReadString(), Name = input.ReadString(),
                        Password = input.ReadString(), AllowHttp = input.ReadBoolean() };
            }
            finally { Array.Clear(clear, 0, clear.Length); }
        }

        internal static int ReadAttempts(CampusAccount account, out DateTimeOffset last)
        {
            last = DateTimeOffset.MinValue;
            if (!File.Exists(AttemptFile))
                return 0;
            var parts = File.ReadAllText(AttemptFile, Utf8).Split('|');
            if (parts.Length > 0 && parts[0] != account.Version)
                return 0;
            int count;
            if (parts.Length != 3 || !Int32.TryParse(parts[1], out count) ||
                !DateTimeOffset.TryParseExact(parts[2], "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out last))
                return 2;
            return count;
        }

        internal static void RecordAttempt(CampusAccount account, int count)
        {
            var entry = account.Version + "|" + count.ToString(CultureInfo.InvariantCulture) +
                "|" + DateTimeOffset.UtcNow.ToString("O");
            Replace(AttemptFile, Utf8.GetBytes(entry));
        }

        internal static void ClearAttempts()
        {
            File.Delete(AttemptFile);
        }

        internal static void Report(string status)
        {
            Replace(StatusFile, Utf8.GetBytes(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz") + "\r\n" + status));
        }

        internal static string[] ReadStatus()
        {
            try
            {
                using (var file = new FileStream(StatusFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(file, Utf8))
                    return new[] { reader.ReadLine() ?? "", reader.ReadLine() ?? "" };
            }
            catch (IOException) { return new string[0]; }
        }
    }

    internal static class Watcher
    {
        internal static string Check(bool background, bool checkForm)
        {
            var network = CampusNetwork.WaitForAddress(background);
            if (network == null)
                return "waiting_wifi";
            using (var portal = new CampusPortal(network.Address))
            {
                if (checkForm)
                    return "portal_form_verified (" + portal.ReadLegacyForm(portal.KnownLanding()).Fields.Count + " fields)";

                Uri redirect = null;
                try
                {
                    if (portal.Probe(out redirect))
                    {
                        if (background)
                            LocalState.ClearAttempts();
                        return "online";
                    }
                }
                catch (Exception error)
                {
                    if (!CampusPortal.IsRequestFailure(error))
                        throw;
                }

                if (redirect == null)
                {
                    if (!network.HasRecentPortalEvent())
                        return "offline";
                    redirect = portal.KnownLanding();
                }
                if (!CampusPortal.IsPortal(redirect))
                    return "other_portal";

                PortalForm form;
                try { form = portal.ReadForm(redirect); }
                catch (Exception error)
                {
                    if (!CampusPortal.IsRequestFailure(error))
                        throw;
                    return "portal_unavailable";
                }
                if (!background)
                    return form.Endpoint == null ? "portal_https_ready" : "portal_http_ready";

                var account = LocalState.ReadAccount();
                if (account == null)
                    return "account_missing";
                if (form.Endpoint != null && !account.AllowHttp)
                    return "http_consent_needed";

                DateTimeOffset last;
                int attempts = LocalState.ReadAttempts(account, out last);
                if (attempts >= 2)
                    return "manual_login_needed";
                if (DateTimeOffset.UtcNow - last < TimeSpan.FromMinutes(15))
                    return "waiting_to_retry";
                if (!network.IsCurrent())
                    return "waiting_wifi";

                LocalState.RecordAttempt(account, attempts + 1);
                try
                {
                    portal.Submit(form, account.Name, account.Password);
                    Thread.Sleep(3000);
                    Uri ignored;
                    if (network.IsCurrent() && portal.Probe(out ignored))
                    {
                        LocalState.ClearAttempts();
                        return "login_restored";
                    }
                }
                catch (Exception error)
                {
                    if (!CampusPortal.IsRequestFailure(error))
                        throw;
                }
                return "login_unverified";
            }
        }
    }

    internal static class ScheduledChecks
    {
        private const int TimeTrigger = 1;
        private const int LogonTrigger = 9;
        private const int EventTrigger = 0;
        private const int ExecAction = 0;
        private const int CreateOrUpdate = 6;
        private const int InteractiveToken = 3;
        private const int IgnoreNew = 2;
        private const int FileNotFound = unchecked((int)0x80070002);
        internal static readonly string TaskName = "CMCC-EDU Campus Reconnect " + LocalState.Sid;

        private static dynamic Root()
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            service.Connect();
            return service.GetFolder(@"\");
        }

        private static dynamic Find(dynamic root)
        {
            try { return root.GetTask(TaskName); }
            catch (FileNotFoundException) { return null; }
            catch (System.Runtime.InteropServices.COMException error)
            {
                if (error.ErrorCode != FileNotFound)
                    throw;
                return null;
            }
        }

        internal static bool Enabled()
        {
            dynamic task = Find(Root());
            return task != null && task.Enabled;
        }

        internal static void Stop()
        {
            dynamic task = Find(Root());
            if (task == null)
                return;
            task.Enabled = false;
            task.Stop(0);
        }

        internal static void Install(string executable)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            service.Connect();
            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "Check CMCC-EDU over Wi-Fi and reconnect through the campus portal.";
            definition.Principal.UserId = LocalState.Sid;
            definition.Principal.LogonType = InteractiveToken;
            definition.Principal.RunLevel = 0;
            definition.Settings.Enabled = true;
            definition.Settings.Hidden = false;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.MultipleInstances = IgnoreNew;
            definition.Settings.ExecutionTimeLimit = "PT2M";
            definition.Settings.RunOnlyIfIdle = false;

            dynamic periodic = definition.Triggers.Create(TimeTrigger);
            periodic.StartBoundary = DateTime.Now.AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            periodic.Repetition.Interval = "PT1M";
            periodic.Enabled = true;
            dynamic logon = definition.Triggers.Create(LogonTrigger);
            logon.UserId = LocalState.Sid;
            logon.Enabled = true;
            dynamic eventTrigger = definition.Triggers.Create(EventTrigger);
            eventTrigger.Subscription = "<QueryList><Query Id=\"0\" Path=\"" + CampusNetwork.NcsiLog +
                "\"><Select Path=\"" + CampusNetwork.NcsiLog +
                "\">*[System[EventID=4042] and EventData[Data[@Name='CapabilityChangeReason']='7']]</Select></Query></QueryList>";
            eventTrigger.Enabled = true;

            dynamic action = definition.Actions.Create(ExecAction);
            action.Path = executable;
            action.Arguments = "--watch";
            action.WorkingDirectory = Path.GetDirectoryName(executable);
            dynamic root = service.GetFolder(@"\");
            dynamic task = root.RegisterTaskDefinition(TaskName, definition, CreateOrUpdate, LocalState.Sid,
                null, InteractiveToken, null);
            task.Run(null);
        }

        internal static void Enable(string runningExecutable)
        {
            var executable = LocalState.InstalledExe;
            if (!String.Equals(runningExecutable, executable, StringComparison.OrdinalIgnoreCase))
            {
                var bytes = File.ReadAllBytes(runningExecutable);
                if (!File.Exists(executable) || !bytes.SequenceEqual(File.ReadAllBytes(executable)))
                {
                    Stop();
                    LocalState.Replace(executable, bytes);
                }
            }
            Install(executable);
        }
    }
}
