// Cisco Reset - a pretend FortiGate 60E/60F for testing (no real firewall needed).
// It answers Telnet like FortiOS: "login:", "Password:", "FGT60F # ", and "execute factoryreset" with (y/n).
// C# 5 / .NET Framework 4.5+ compatible.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CiscoReset.Test
{
    public class FakeFortigate
    {
        public string Hostname = "FGT60F";
        public string Username = "admin", Password = "pass";
        public bool Vdoms;                // prompt "FGT60F (global) # "
        public bool ForcePasswordChange;  // first login after a reset
        public bool Banner;               // pre-login disclaimer: (Press 'a' to accept):
        public bool FactoryResetDisabled; // answers "Command fail" (e.g. an admin profile without the right)

        // what happened
        public volatile bool FactoryReset, Refused;
        public readonly List<string> Commands = new List<string>();

        public int Port { get; private set; }
        TcpListener listener;

        public FakeFortigate Start()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var t = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        TcpClient c = listener.AcceptTcpClient();
                        new Thread(() => Serve(c)) { IsBackground = true }.Start();
                    }
                }
                catch { }
            }) { IsBackground = true };
            t.Start();
            return this;
        }

        public void Stop() { try { listener.Stop(); } catch { } }

        class Conn
        {
            public NetworkStream S;
            public bool Echo = true;
            bool lastCr;
            public void Write(string s) { byte[] b = Encoding.ASCII.GetBytes(s); S.Write(b, 0, b.Length); }

            public string ReadLine()
            {
                var sb = new StringBuilder();
                while (true)
                {
                    int b = S.ReadByte();
                    if (b < 0) throw new System.IO.EndOfStreamException();
                    if (b == 255)
                    {
                        int v = S.ReadByte();
                        if (v >= 251 && v <= 254) S.ReadByte();
                        else if (v == 250) { while (S.ReadByte() != 240) { } }
                        continue;
                    }
                    if (b == 10 || b == 0) { if (lastCr) { lastCr = false; continue; } }
                    lastCr = b == 13;
                    if (b == 13 || b == 10) { if (Echo) Write("\r\n"); return sb.ToString(); }
                    sb.Append((char)b);
                    if (Echo) Write(((char)b).ToString());
                }
            }
        }

        void Serve(TcpClient c)
        {
            var conn = new Conn { S = c.GetStream() };
            try
            {
                conn.S.Write(new byte[] { 255, 251, 1, 255, 251, 3 }, 0, 6);   // WILL ECHO, WILL SGA
                if (Banner)
                {
                    conn.Write("\r\nAuthorised lab use only.\r\n(Press 'a' to accept):");
                    if (conn.ReadLine().Trim() != "a") return;
                }

                int tries = 0;
                while (true)
                {
                    conn.Write("\r\n" + Hostname + " login: ");
                    string u = conn.ReadLine().Trim();
                    conn.Write("Password: ");
                    conn.Echo = false;
                    string p = conn.ReadLine();
                    conn.Echo = true;
                    conn.Write("\r\n");
                    if (u == Username && p == Password) break;
                    conn.Write("Login incorrect\r\n");
                    if (++tries >= 3) return;
                }
                if (ForcePasswordChange)
                {
                    conn.Write("You are forced to change your password. Please input a new password.\r\nNew Password: ");
                    conn.ReadLine();
                    return;
                }
                conn.Write("Welcome!\r\n");

                string prompt = Hostname + (Vdoms ? " (global)" : "") + " # ";
                while (true)
                {
                    conn.Write("\r\n" + prompt);
                    string cmd = conn.ReadLine().Trim();
                    lock (Commands) Commands.Add(cmd);
                    if (cmd.Length == 0) continue;
                    if (cmd == "execute factoryreset")
                    {
                        if (FactoryResetDisabled) { conn.Write("Command fail. Return code -37\r\n"); continue; }
                        conn.Write("This operation will reset the system to factory default!\r\nDo you want to continue? (y/n)");
                        string a = conn.ReadLine().Trim();
                        if (a != "y") { Refused = true; conn.Write("\r\n"); continue; }
                        FactoryReset = true;
                        conn.Write("\r\n\r\nSystem is resetting to factory default...\r\n");
                        Thread.Sleep(300);
                        return;
                    }
                    if (cmd == "exit") return;
                    conn.Write("Unknown action 0\r\nCommand fail. Return code -1\r\n");
                }
            }
            catch { }
            finally
            {
                try
                {
                    c.Client.Shutdown(SocketShutdown.Send);
                    c.Client.ReceiveTimeout = 1000;
                    var b = new byte[256];
                    while (c.Client.Receive(b) > 0) { }
                }
                catch { }
                c.Close();
            }
        }
    }
}
