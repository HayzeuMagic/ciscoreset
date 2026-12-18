// Cisco Reset - logs in to one device over Telnet and types:
//   enable, write erase, delete vlan.dat (switches only), reload
// waiting for the right prompt before every answer.
// SaveConfig logs in the same way and types "wr" (write memory) instead.
// A FortiGate (60E/60F) gets its own login and "execute factoryreset" instead (see RunFortigate).
// C# 5 / .NET Framework 4.5+ compatible.
using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CiscoReset
{
    public class Credentials
    {
        public string Username = "admin";
        public string Password = "pass";
        public string EnablePassword = "pass";
        public string FortiUsername = "admin";   // FortiGate login (no enable step on FortiOS)
        public string FortiPassword = "pass";
    }

    public class ResetResult
    {
        public bool Ok;
        public string Message = "";
        public string Hostname = "";
    }

    class ResetFailed : Exception
    {
        public ResetFailed(string msg) : base(msg) { }
    }

    public static class Resetter
    {
        const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        // A prompt is the last line of the text, e.g. "COREbaba-12>" or "COREbaba-12#".
        static readonly Regex RxUserPrompt = new Regex(@"(?:\A|[\r\n])([^\s>#\[\]]{1,63})> ?\z", O);
        static readonly Regex RxPrivPrompt = new Regex(@"(?:\A|[\r\n])([^\s>#\[\]]{1,63})# ?\z", O);
        static readonly Regex RxUsername = new Regex(@"(?:username|login): ?\z", O);
        static readonly Regex RxPassword = new Regex(@"password: ?\z", O);
        static readonly Regex RxBadLogin = new Regex(@"% ?(bad passwords|login invalid|authentication failed|bad secrets|access denied)", O);
        static readonly Regex RxNoVtyPass = new Regex(@"password required, but none set", O);
        static readonly Regex RxNoEnablePass = new Regex(@"% ?no password set", O);
        static readonly Regex RxConfirm = new Regex(@"\[confirm\] ?\z", O);
        static readonly Regex RxSave = new Regex(@"\[yes/no\]: ?\z", O);
        static readonly Regex RxDeleteName = new Regex(@"delete filename \[[^\]]*\]\? ?\z", O);
        static readonly Regex RxConfigMode = new Regex(@"(?:\A|[\r\n])[^\s>#]{1,63}\([^)]*\)# ?\z", O);

        // FortiOS: the prompt has a space before the #, e.g. "FGT60F # " or "FGT60F (global) # ".
        static readonly Regex RxFortiPrompt = new Regex(@"(?:\A|[\r\n])([^\s>#\[\]()]{1,63})(?: \([^)]*\))? # ?\z", O);
        static readonly Regex RxFortiLogin = new Regex(@"login: ?\z", O);
        static readonly Regex RxFortiBadLogin = new Regex(@"login incorrect|login failed|permission denied", O);
        static readonly Regex RxFortiNewPass = new Regex(@"(forced to change your password|new password: ?\z)", O);
        static readonly Regex RxFortiBanner = new Regex(@"\(press 'a' to accept\): ?\z", O);
        static readonly Regex RxYesNo = new Regex(@"\(y/n\) ?\z", O);
        static readonly Regex RxFortiResetting = new Regex(@"resetting to factory default|system is (rebooting|resetting)", O);

        const int StepTimeout = 30000;

        /// <summary>
        /// Resets one device. progress(percent, text) reports what is happening; log(line) gets the session text.
        /// pcNumber is used to check the device's name (COREbaba-12 must belong to PC 12) when checkName is true.
        /// </summary>
        public static ResetResult Run(Device dev, string address, int pcNumber, Credentials cred, bool checkName,
                                      Action<int, string> progress, Action<string> log, CancellationToken ct)
        {
            if (dev.Kind == DeviceKind.Fortigate) return RunFortigate(address, pcNumber, cred, checkName, progress, log, ct);
            var r = new ResetResult();
            string host;
            int port;
            Device.SplitHostPort(address, out host, out port);
            var lines = new LineLog(log);
            bool erased = false;
            try
            {
                progress(5, "Connecting...");
                TelnetSession t;
                try { t = TelnetSession.Connect(host, port, 4000, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    throw new ResetFailed("Can't reach " + address + " (Telnet). Is it on and set up? Nothing was changed.");
                }
                using (t)
                using (ct.Register(t.Dispose))
                {
                    t.Received += lines.Add;

                    progress(15, "Logging in...");
                    r.Hostname = Login(t, cred, lines, ct);
                    progress(35, "Logged in to " + r.Hostname);

                    if (checkName)
                    {
                        Match m = Regex.Match(r.Hostname, @"(\d{1,2})$");
                        int n;
                        if (m.Success && int.TryParse(m.Groups[1].Value, out n) && n != pcNumber)
                            throw new ResetFailed(r.Hostname + " looks like PC " + n + "'s device, not PC " + pcNumber +
                                                  "'s. Nothing was erased. Check the PC number.");
                    }

                    // ---- write erase
                    progress(45, "Erasing the saved configuration (write erase)...");
                    string outText = Command(t, "write erase", lines, ct);
                    if (Regex.IsMatch(outText, @"%\s*(error|invalid|incomplete)", O))
                        throw new ResetFailed("write erase failed: " + FirstErrorLine(outText));
                    erased = true;

                    // ---- delete vlan.dat (switches only)
                    string warning = null;
                    if (dev.Kind == DeviceKind.Switch)
                    {
                        progress(65, "Deleting vlan.dat...");
                        outText = Command(t, "delete vlan.dat", lines, ct);
                        if (Regex.IsMatch(outText, @"no such file", O))
                            lines.Note("vlan.dat was not there (already deleted).");
                        else if (Regex.IsMatch(outText, @"%\s*(error|invalid)", O))
                            warning = "vlan.dat could not be deleted: " + FirstErrorLine(outText);
                    }

                    // ---- reload
                    progress(85, "Reloading...");
                    Reload(t, lines, ct);
                    lines.Flush();

                    r.Ok = warning == null;
                    r.Message = warning == null ? "Erased and reloading" : "Erased and reloading, but " + warning;
                    progress(100, r.Message);
                }
            }
            catch (OperationCanceledException)
            {
                lines.Flush();
                r.Message = erased ? "Stopped after write erase (not reloaded yet)" : "Stopped. Nothing was erased.";
            }
            catch (ResetFailed ex)
            {
                lines.Flush();
                r.Message = ex.Message;
                if (erased && !r.Message.Contains("erased")) r.Message += " (The configuration was already erased.)";
            }
            catch (Exception ex)
            {
                lines.Flush();
                r.Message = "Error: " + ex.Message + (erased ? " (The configuration was already erased.)" : "");
            }
            return r;
        }

        /// <summary>
        /// Saves the running configuration of one device: logs in and types "wr" (write memory).
        /// Nothing is erased or reloaded. Same progress/log/name-check rules as Run.
        /// </summary>
        public static ResetResult SaveConfig(Device dev, string address, int pcNumber, Credentials cred, bool checkName,
                                             Action<int, string> progress, Action<string> log, CancellationToken ct)
        {
            if (dev.Kind == DeviceKind.Fortigate)
            {
                // FortiOS saves every change as soon as it is made: there is no "wr" to type.
                progress(100, "Nothing to do: a FortiGate saves its configuration by itself");
                return new ResetResult { Ok = true, Message = "Nothing to do: a FortiGate saves its configuration by itself" };
            }
            var r = new ResetResult();
            string host;
            int port;
            Device.SplitHostPort(address, out host, out port);
            var lines = new LineLog(log);
            try
            {
                progress(5, "Connecting...");
                TelnetSession t;
                try { t = TelnetSession.Connect(host, port, 4000, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    throw new ResetFailed("Can't reach " + address + " (Telnet). Is it on and set up? Nothing was saved.");
                }
                using (t)
                using (ct.Register(t.Dispose))
                {
                    t.Received += lines.Add;

                    progress(20, "Logging in...");
                    r.Hostname = Login(t, cred, lines, ct);
                    progress(50, "Logged in to " + r.Hostname);

                    if (checkName)
                    {
                        Match m = Regex.Match(r.Hostname, @"(\d{1,2})$");
                        int n;
                        if (m.Success && int.TryParse(m.Groups[1].Value, out n) && n != pcNumber)
                            throw new ResetFailed(r.Hostname + " looks like PC " + n + "'s device, not PC " + pcNumber +
                                                  "'s. Nothing was saved. Check the PC number.");
                    }

                    progress(70, "Saving the configuration (wr)...");
                    string outText = Command(t, "wr", lines, ct);
                    if (Regex.IsMatch(outText, @"%\s*(error|invalid|incomplete|ambiguous)", O))
                        throw new ResetFailed("wr failed: " + FirstErrorLine(outText));
                    t.Send("exit");
                    lines.Flush();

                    r.Ok = true;
                    r.Message = Regex.IsMatch(outText, @"\[OK\]", O) ? "Configuration saved [OK]" : "Configuration saved";
                    progress(100, r.Message);
                }
            }
            catch (OperationCanceledException)
            {
                lines.Flush();
                r.Message = "Stopped. Not saved.";
            }
            catch (ResetFailed ex)
            {
                lines.Flush();
                // Login() says "Nothing was erased." - true, but here the point is nothing was saved.
                r.Message = ex.Message.Replace("Nothing was erased.", "Nothing was saved.");
            }
            catch (Exception ex)
            {
                lines.Flush();
                r.Message = "Error: " + ex.Message;
            }
            return r;
        }

        // ================================================================== FortiGate 60E / 60F
        /// <summary>
        /// Resets a FortiGate: logs in (login: / Password:) and types "execute factoryreset", answering y.
        /// The FortiGate erases its configuration and restarts with the factory settings (192.168.1.99).
        /// </summary>
        static ResetResult RunFortigate(string address, int pcNumber, Credentials cred, bool checkName,
                                        Action<int, string> progress, Action<string> log, CancellationToken ct)
        {
            var r = new ResetResult();
            string host;
            int port;
            Device.SplitHostPort(address, out host, out port);
            var lines = new LineLog(log);
            bool confirmed = false;
            try
            {
                progress(5, "Connecting...");
                TelnetSession t;
                try { t = TelnetSession.Connect(host, port, 4000, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    throw new ResetFailed("Can't reach " + address + " (Telnet). Is it on, and is telnet in the interface's allowaccess? Nothing was changed.");
                }
                using (t)
                using (ct.Register(t.Dispose))
                {
                    t.Received += lines.Add;

                    progress(15, "Logging in...");
                    r.Hostname = FortiLogin(t, cred, lines, ct);
                    progress(40, "Logged in to " + r.Hostname);

                    if (checkName)
                    {
                        // Only "-12" / "_12" endings count: the default FortiGate name is its serial number (FGT60FTK2109xxxx).
                        Match m = Regex.Match(r.Hostname, @"[-_](\d{1,2})$");
                        int n;
                        if (m.Success && int.TryParse(m.Groups[1].Value, out n) && n != pcNumber)
                            throw new ResetFailed(r.Hostname + " looks like PC " + n + "'s device, not PC " + pcNumber +
                                                  "'s. Nothing was reset. Check the PC number.");
                    }

                    progress(60, "Factory reset (execute factoryreset)...");
                    t.Send("execute factoryreset");
                    var pats = new[] { RxYesNo, RxFortiPrompt };
                    int i = t.Expect(pats, StepTimeout, ct);
                    if (i == 1)
                        throw new ResetFailed("execute factoryreset failed: " + LastLine(t.LastBefore) + ". Nothing was reset.");
                    if (i == TelnetSession.Closed) throw new ResetFailed("The FortiGate closed the connection before asking to confirm. Nothing was reset.");
                    if (i == TelnetSession.Timeout) throw new ResetFailed("No answer from the FortiGate after 'execute factoryreset'. Nothing was reset.");

                    // "This operation will reset the system to factory default! Do you want to continue? (y/n)"
                    t.Send("y");
                    confirmed = true;
                    lines.Note("(answered y)");
                    progress(85, "Resetting to factory default...");

                    i = t.Expect(new[] { RxFortiResetting, RxFortiPrompt }, StepTimeout, ct);
                    if (i == 1)
                        throw new ResetFailed("The FortiGate did not reset: " + LastLine(t.LastBefore) + ".");
                    if (i == TelnetSession.Timeout)
                        throw new ResetFailed("No answer from the FortiGate after confirming the factory reset. Check it with the console cable.");
                    if (i == 0) t.WaitClosed(15000, ct);
                    lines.Flush();

                    r.Ok = true;
                    r.Message = "Factory reset and restarting (comes back as 192.168.1.99)";
                    progress(100, r.Message);
                }
            }
            catch (OperationCanceledException)
            {
                lines.Flush();
                r.Message = confirmed ? "Stopped after confirming the factory reset (it may still be resetting)" : "Stopped. Nothing was reset.";
            }
            catch (ResetFailed ex)
            {
                lines.Flush();
                r.Message = ex.Message.Replace("Nothing was erased.", "Nothing was reset.");
            }
            catch (Exception ex)
            {
                lines.Flush();
                r.Message = "Error: " + ex.Message + (confirmed ? " (The factory reset was already confirmed.)" : "");
            }
            return r;
        }

        /// <summary>Logs in to a FortiGate and gets to the "NAME # " prompt. Returns the hostname.</summary>
        static string FortiLogin(TelnetSession t, Credentials cred, LineLog lines, CancellationToken ct)
        {
            // Cisco prompts are checked too, so a Cisco router at this address gives a clear message.
            var pats = new[] { RxFortiLogin, RxUsername, RxPassword, RxFortiPrompt, RxFortiBadLogin, RxFortiNewPass, RxFortiBanner,
                               RxPrivPrompt, RxUserPrompt, RxBadLogin };
            int userTries = 0, passTries = 0, nudges = 0, banners = 0;
            DateTime end = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < end)
            {
                int i = t.Expect(pats, 4000, ct);
                switch (i)
                {
                    case 0:   // FGT60F login:
                    case 1:   // Username:
                        if (++userTries > 1)
                            throw new ResetFailed("Wrong FortiGate username or password (" + cred.FortiUsername + "). Nothing was reset. Check Settings.");
                        t.Send(cred.FortiUsername);
                        break;
                    case 2:   // Password:
                        if (++passTries > 2)
                            throw new ResetFailed("Wrong FortiGate password. Nothing was reset. Check Settings.");
                        t.Send(cred.FortiPassword);
                        lines.Note("(password sent)");
                        break;
                    case 3:   // FGT60F #
                        return t.LastMatch.Groups[1].Value;
                    case 4:   // "Login incorrect" - a new login: prompt follows, and userTries catches that
                    case 9:
                        break;
                    case 5:
                        throw new ResetFailed("The FortiGate wants a new admin password (first login after a reset). " +
                                              "Set it with the console cable or the web page first. Nothing was reset.");
                    case 6:   // pre-login banner
                        if (++banners > 2) throw new ResetFailed("The FortiGate login banner keeps coming back. Nothing was reset.");
                        t.Send("a");
                        break;
                    case 7:   // HOST#
                    case 8:   // HOST>
                        throw new ResetFailed(t.LastMatch.Groups[1].Value + " is a Cisco device, not a FortiGate. Nothing was reset. " +
                                              "Untick the FortiGate tile and tick the Cisco one instead.");
                    case TelnetSession.Closed:
                        throw new ResetFailed("The FortiGate closed the connection while logging in. Nothing was reset." +
                                              (userTries > 0 ? " (Wrong username or password?)" : ""));
                    case TelnetSession.Timeout:
                        if (++nudges > 3) throw new ResetFailed("No login prompt from the FortiGate. Nothing was reset.");
                        t.Send("");
                        break;
                }
            }
            throw new ResetFailed("Could not log in to the FortiGate (took too long). Nothing was reset.");
        }

        static string LastLine(string text)
        {
            string[] parts = (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = parts.Length - 1; i >= 0; i--)
                if (parts[i].Trim().Length > 0 && !parts[i].Trim().StartsWith("execute ")) return parts[i].Trim();
            return "no output";
        }

        static string FirstErrorLine(string text)
        {
            foreach (string l in text.Split('\r', '\n'))
                if (l.Contains("%")) return l.Trim();
            return text.Trim();
        }

        /// <summary>Logs in and gets to the # prompt. Returns the device's hostname.</summary>
        static string Login(TelnetSession t, Credentials cred, LineLog lines, CancellationToken ct)
        {
            var pats = new[] { RxUsername, RxPassword, RxPrivPrompt, RxUserPrompt, RxBadLogin, RxNoVtyPass, RxNoEnablePass, RxConfigMode, RxFortiPrompt };
            int userTries = 0, passTries = 0, enableTries = 0, enableCmds = 0, nudges = 0;
            bool enableSent = false;
            DateTime end = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < end)
            {
                int i = t.Expect(pats, 4000, ct);
                switch (i)
                {
                    case 0:   // Username:
                        if (++userTries > 1) throw new ResetFailed("Wrong username or password (" + cred.Username + "). Nothing was erased.");
                        t.Send(cred.Username);
                        break;
                    case 1:   // Password:
                        if (!enableSent)
                        {
                            if (++passTries > 1) throw new ResetFailed("Wrong Telnet password. Nothing was erased. Check Settings.");
                            t.Send(cred.Password);
                        }
                        else
                        {
                            if (++enableTries > 1) throw new ResetFailed("Wrong enable password. Nothing was erased. Check Settings.");
                            t.Send(cred.EnablePassword);
                        }
                        lines.Note("(password sent)");
                        break;
                    case 2:   // HOST#
                        return t.LastMatch.Groups[1].Value;
                    case 3:   // HOST>
                        if (++enableCmds > 2) throw new ResetFailed("Wrong enable password. Nothing was erased. Check Settings.");
                        t.Send("enable");
                        enableSent = true;
                        break;
                    case 4:
                        throw new ResetFailed((enableSent ? "Wrong enable password" : "Wrong username or password") + ". Nothing was erased. Check Settings.");
                    case 5:
                        throw new ResetFailed("Telnet login isn't set up on this device (no vty password). Nothing was erased.");
                    case 6:
                        throw new ResetFailed("The device has no enable password, so it can't be reset over Telnet. Nothing was erased.");
                    case 7:   // HOST(config)#  - someone left it in config mode
                        t.Send("end");
                        break;
                    case 8:   // "FGT60F # " - the EDGE address answers with a FortiGate, not a Cisco router
                        throw new ResetFailed(t.LastMatch.Groups[1].Value + " is a FortiGate, not a Cisco device. Nothing was erased. " +
                                              "Untick this tile and tick the FortiGate one instead.");
                    case TelnetSession.Closed:
                        throw new ResetFailed("The device closed the connection while logging in. Nothing was erased.");
                    case TelnetSession.Timeout:
                        if (++nudges > 3) throw new ResetFailed("No login prompt from the device. Nothing was erased.");
                        t.Send("");   // press Enter to wake it up
                        break;
                }
            }
            throw new ResetFailed("Could not log in (took too long). Nothing was erased.");
        }

        /// <summary>Runs a command at the # prompt, answering its questions with Enter. Returns its output.</summary>
        static string Command(TelnetSession t, string cmd, LineLog lines, CancellationToken ct)
        {
            t.Send(cmd);
            var output = new StringBuilder();
            var pats = new[] { RxConfirm, RxDeleteName, RxPrivPrompt, RxSave };
            int answers = 0;
            while (true)
            {
                int i = t.Expect(pats, StepTimeout, ct);
                output.Append(t.LastBefore);
                if (i == 2) return output.ToString();
                if (i == TelnetSession.Closed) throw new ResetFailed("The device closed the connection during '" + cmd + "'.");
                if (i == TelnetSession.Timeout) throw new ResetFailed("No answer from the device during '" + cmd + "'.");
                output.Append(t.LastMatch.Value);
                if (++answers > 4) throw new ResetFailed("Unexpected questions during '" + cmd + "'.");
                if (i == 3)
                {
                    // never save anything
                    t.Send("no");
                    lines.Note("(answered no)");
                }
                else
                {
                    t.Send("");
                    lines.Note("(pressed Enter)");
                }
            }
        }

        static void Reload(TelnetSession t, LineLog lines, CancellationToken ct)
        {
            t.Send("reload");
            var pats = new[] { RxSave, RxConfirm, RxPrivPrompt };
            for (int n = 0; n < 4; n++)
            {
                int i = t.Expect(pats, StepTimeout, ct);
                switch (i)
                {
                    case 0:   // Save? [yes/no]:  - never save, the config was just erased
                        t.Send("no");
                        lines.Note("(answered no)");
                        break;
                    case 1:   // Proceed with reload? [confirm]
                        t.Send("");
                        lines.Note("(pressed Enter - reloading)");
                        t.WaitClosed(10000, ct);
                        return;
                    case 2:
                        throw new ResetFailed("The device did not reload: " + FirstErrorLine(t.LastBefore));
                    case TelnetSession.Closed:
                        return;   // already reloading
                    default:
                        throw new ResetFailed("No answer from the device after 'reload'.");
                }
            }
            throw new ResetFailed("Unexpected questions during 'reload'.");
        }
    }

    /// <summary>Turns received text into whole lines for the log.</summary>
    class LineLog
    {
        readonly Action<string> log;
        readonly StringBuilder partial = new StringBuilder();
        readonly object lk = new object();

        public LineLog(Action<string> log) { this.log = log; }

        public void Add(string s)
        {
            lock (lk)
            {
                foreach (char c in s)
                {
                    if (c == '\n' || c == '\r') { Emit(); continue; }
                    if (c < ' ' && c != '\t') continue;
                    partial.Append(c);
                }
            }
        }

        public void Note(string s)
        {
            lock (lk) { Emit(); log("    " + s); }
        }

        public void Flush()
        {
            lock (lk) Emit();
        }

        void Emit()
        {
            string line = partial.ToString().TrimEnd();
            partial.Length = 0;
            if (line.Trim().Length > 0) log("  | " + line);
        }
    }
}
