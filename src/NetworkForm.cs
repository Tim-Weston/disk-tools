using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace DiskTools
{
    /// <summary>One Wi-Fi network as "netsh wlan show networks" lists it.</summary>
    public class WifiNetwork
    {
        public string Name = "";
        public string Authentication = "";
        public string Encryption = "";
        public int Signal = -1;
        public bool Open { get { return Authentication.Equals("Open", StringComparison.OrdinalIgnoreCase); } }
    }

    /// <summary>Wi-Fi through Windows' own netsh, for the workshop boot disk where there is no network icon to click.</summary>
    public static class Wifi
    {
        /// <summary>The networks in "netsh wlan show networks mode=bssid", strongest first, one row per name.</summary>
        public static List<WifiNetwork> Parse(string output)
        {
            List<WifiNetwork> list = new List<WifiNetwork>();
            WifiNetwork now = null;
            foreach (string raw in (output ?? "").Split('\n'))
            {
                string line = raw.Trim();
                Match ssid = Regex.Match(line, @"^SSID \d+\s*:\s?(.*)$");
                if (ssid.Success) { now = new WifiNetwork(); now.Name = ssid.Groups[1].Value.Trim(); list.Add(now); continue; }
                if (now == null) { continue; }
                Match pair = Regex.Match(line, @"^([A-Za-z ]+?)\s*:\s*(.*)$");
                if (!pair.Success) { continue; }
                string key = pair.Groups[1].Value.Trim(), value = pair.Groups[2].Value.Trim();
                if (key == "Authentication") { now.Authentication = value; }
                else if (key == "Encryption") { now.Encryption = value; }
                else if (key == "Signal") { int s; if (int.TryParse(value.TrimEnd('%'), out s) && s > now.Signal) { now.Signal = s; } }
            }
            list.RemoveAll(delegate(WifiNetwork n) { return n.Name == ""; });      // hidden networks have no name to connect by
            Dictionary<string, WifiNetwork> best = new Dictionary<string, WifiNetwork>();
            foreach (WifiNetwork n in list) { WifiNetwork had; if (!best.TryGetValue(n.Name, out had) || n.Signal > had.Signal) { best[n.Name] = n; } }
            List<WifiNetwork> result = new List<WifiNetwork>(best.Values);
            result.Sort(delegate(WifiNetwork a, WifiNetwork b) { return b.Signal.CompareTo(a.Signal); });
            return result;
        }

        /// <summary>The profile Windows needs to join a network: WPA2 or WPA3 personal with a password, or an open network.</summary>
        public static string Profile(WifiNetwork network, string password)
        {
            string name = SecurityElement.Escape(network.Name);
            StringBuilder hex = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(network.Name)) { hex.Append(b.ToString("X2")); }
            bool wpa3 = network.Authentication.IndexOf("WPA3", StringComparison.OrdinalIgnoreCase) >= 0 && network.Authentication.IndexOf("WPA2", StringComparison.OrdinalIgnoreCase) < 0;
            string security = network.Open
                ? "<authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption>"
                : "<authEncryption><authentication>" + (wpa3 ? "WPA3SAE" : "WPA2PSK") + "</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>"
                    + "<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>" + SecurityElement.Escape(password) + "</keyMaterial></sharedKey>";
            return "<?xml version=\"1.0\"?>\r\n<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\"><name>" + name + "</name><SSIDConfig><SSID><hex>" + hex + "</hex><name>" + name
                + "</name></SSID></SSIDConfig><connectionType>ESS</connectionType><connectionMode>manual</connectionMode><MSM><security>" + security + "</security></MSM></WLANProfile>\r\n";
        }

        static string Netsh { get { return Path.Combine(Environment.SystemDirectory, "netsh.exe"); } }

        /// <summary>Empty when Wi-Fi can be used; otherwise why not, in words.</summary>
        public static string WhyNot()
        {
            try { Run.Tool(Path.Combine(Environment.SystemDirectory, "net.exe"), "start wlansvc", null); } catch (Exception) { }
            Ran ran;
            try { ran = Run.Tool(Netsh, "wlan show interfaces", null); } catch (Exception e) { return e.Message; }
            if (ran.Output.IndexOf("is not running", StringComparison.OrdinalIgnoreCase) >= 0 || ran.Output.IndexOf("not recognized", StringComparison.OrdinalIgnoreCase) >= 0 || ran.Output.IndexOf("command was not found", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "This Windows has no Wi-Fi service running. The boot disk needs its Wi-Fi build for wireless; a network cable works without it.";
            }
            if (ran.Output.IndexOf("There is no wireless interface", StringComparison.OrdinalIgnoreCase) >= 0 || !Regex.IsMatch(ran.Output, @"^\s*Name\s*:", RegexOptions.Multiline))
            {
                return "No Wi-Fi card is working in this PC yet. Press Load a driver, pick the WiFi folder on the boot disk, then come back here.";
            }
            return "";
        }

        public static List<WifiNetwork> Scan()
        {
            return Parse(Run.Tool(Netsh, "wlan show networks mode=bssid", null).Output);
        }

        public static string Connect(WifiNetwork network, string password)
        {
            string file = Path.Combine(Path.GetTempPath(), "disktools-wifi-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(file, Profile(network, password), new UTF8Encoding(false));
                Ran add = Run.Tool(Netsh, "wlan add profile filename=\"" + file + "\" user=all", null);
                if (!add.Ok) { return "Windows would not take the network's details: " + Run.Tail(add.Output, 300); }
            }
            finally { try { File.Delete(file); } catch (Exception) { } }      // the file holds the password
            Ran go = Run.Tool(Netsh, "wlan connect name=\"" + network.Name.Replace("\"", "") + "\"", null);
            if (!go.Ok) { return "Could not start connecting: " + Run.Tail(go.Output, 300); }
            for (int i = 0; i < 40; i++)
            {
                System.Threading.Thread.Sleep(500);
                string state = Run.Tool(Netsh, "wlan show interfaces", null).Output;
                if (Regex.IsMatch(state, @"^\s*State\s*:\s*connected\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)) { return ""; }
            }
            return "It did not connect in 20 seconds. Check the password and that the network is in range.";
        }

        /// <summary>This PC's IPv4 addresses, one line each, from ipconfig.</summary>
        public static string Addresses()
        {
            StringBuilder b = new StringBuilder();
            try
            {
                string adapter = "";
                foreach (string raw in Run.Tool(Path.Combine(Environment.SystemDirectory, "ipconfig.exe"), "", null).Output.Split('\n'))
                {
                    string line = raw.TrimEnd();
                    if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && line.EndsWith(":")) { adapter = line.TrimEnd(':'); }
                    Match ip = Regex.Match(line, @"IPv4 Address[ .]*:\s*([\d.]+)");
                    if (ip.Success) { b.Append(adapter).Append(": ").Append(ip.Groups[1].Value).Append("\r\n"); }
                }
            }
            catch (Exception) { }
            return b.Length == 0 ? "No network address yet." : b.ToString().TrimEnd();
        }
    }

    /// <summary>Network on the boot disk: what address the PC has, join a Wi-Fi network, connect a shared folder on the NAS.</summary>
    class NetworkForm : Form
    {
        readonly Label addresses = new Label();
        readonly Label wifiNote = new Label();
        readonly ListBox networks = new ListBox();
        readonly TextBox password = new TextBox();
        readonly Button connect = new Button();
        readonly TextBox share = new TextBox();
        readonly TextBox user = new TextBox();
        readonly TextBox sharePassword = new TextBox();
        readonly Label shareNote = new Label();
        List<WifiNetwork> found = new List<WifiNetwork>();

        public NetworkForm()
        {
            Text = "Network";
            Font = Theme.F("Segoe UI", 9f, FontStyle.Regular);
            BackColor = Theme.Page;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int w = Math.Min(640, Theme.D(area.Width) - 20) - 28, y = 12;

            y = Caption("THIS PC'S ADDRESS", y, w);
            addresses.SetBounds(14, y, w, 50);
            addresses.UseMnemonic = false;
            Controls.Add(addresses);
            y += 54;

            y = Caption("WI-FI", y, w);
            wifiNote.SetBounds(14, y, w, 32);
            wifiNote.UseMnemonic = false;
            wifiNote.ForeColor = Theme.Muted;
            Controls.Add(wifiNote);
            y += 36;
            networks.SetBounds(14, y, w, 124);
            networks.IntegralHeight = false;
            networks.SelectedIndexChanged += delegate { Ready(); };
            Controls.Add(networks);
            y += 130;
            Label pw = new Label(); pw.Text = "Password:"; pw.SetBounds(14, y + 4, 70, 20); Controls.Add(pw);
            password.UseSystemPasswordChar = true;
            password.SetBounds(86, y, w - 72 - 220, 24);
            password.TextChanged += delegate { Ready(); };
            Controls.Add(password);
            Button scan = new Button(); scan.Text = "Look again"; scan.FlatStyle = FlatStyle.System; scan.SetBounds(14 + w - 210, y - 1, 100, 26); scan.Click += delegate { ScanNow(); }; Controls.Add(scan);
            connect.Text = "Connect"; connect.FlatStyle = FlatStyle.System; connect.Enabled = false; connect.SetBounds(14 + w - 104, y - 1, 104, 26); connect.Click += delegate { ConnectNow(); }; Controls.Add(connect);
            y += 38;

            y = Caption("A SHARED FOLDER (FOR SAVING OR RESTORING AN IMAGE OVER THE NETWORK)", y, w);
            Label s1 = new Label(); s1.Text = "Folder:"; s1.SetBounds(14, y + 4, 70, 20); Controls.Add(s1);
            share.SetBounds(86, y, w - 72, 24); Controls.Add(share);
            y += 30;
            Label s2 = new Label(); s2.Text = "User:"; s2.SetBounds(14, y + 4, 70, 20); Controls.Add(s2);
            user.SetBounds(86, y, 150, 24); Controls.Add(user);
            Label s3 = new Label(); s3.Text = "Password:"; s3.SetBounds(248, y + 4, 64, 20); Controls.Add(s3);
            sharePassword.UseSystemPasswordChar = true;
            sharePassword.SetBounds(314, y, Math.Max(80, w - 300 - 124), 24); Controls.Add(sharePassword);
            Button map = new Button(); map.Text = "Connect it"; map.FlatStyle = FlatStyle.System; map.SetBounds(14 + w - 104, y - 1, 104, 26); map.Click += delegate { MapNow(); }; Controls.Add(map);
            y += 32;
            shareNote.SetBounds(14, y, w, 34);
            shareNote.UseMnemonic = false;
            shareNote.ForeColor = Theme.Muted;
            shareNote.Text = "Type it as \\\\server\\share. Once connected, type the same \\\\server\\share\\folder in Save an image or Restore an image.";
            Controls.Add(shareNote);
            y += 40;

            Button close = new Button(); close.Text = "Close"; close.FlatStyle = FlatStyle.System; close.SetBounds(14 + w - 92, y, 92, 30); close.Click += delegate { Close(); };
            CancelButton = close;
            Controls.Add(close);
            ClientSize = new Size(w + 28, y + 42);
            Theme.Up(this);
            Shown += delegate { Refill(); };
        }

        int Caption(string text, int y, int w)
        {
            Label l = new Label();
            l.Text = text;
            l.Font = Theme.F("Segoe UI", 8f, FontStyle.Bold);
            l.ForeColor = Theme.Muted;
            l.SetBounds(14, y, w, 18);
            Controls.Add(l);
            return y + 20;
        }

        void Ready()
        {
            WifiNetwork n = networks.SelectedIndex >= 0 && networks.SelectedIndex < found.Count ? found[networks.SelectedIndex] : null;
            password.Enabled = n != null && !n.Open;
            connect.Enabled = n != null && (n.Open || password.Text.Length >= 8);
        }

        void Refill()
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                addresses.Text = Wifi.Addresses();
                string why = Wifi.WhyNot();
                wifiNote.ForeColor = why == "" ? Theme.Muted : Theme.Amber;
                wifiNote.Text = why == "" ? "Pick the network, type its password, press Connect." : why;
                networks.Enabled = why == "";
                if (why == "") { Fill(); } else { networks.Items.Clear(); found.Clear(); }
            }
            finally { Cursor = Cursors.Default; }
            Ready();
        }

        void Fill()
        {
            found = Wifi.Scan();
            networks.Items.Clear();
            foreach (WifiNetwork n in found) { networks.Items.Add(n.Name + "     " + (n.Signal >= 0 ? n.Signal + "%" : "") + "     " + (n.Open ? "open, no password" : n.Authentication)); }
            if (found.Count == 0) { networks.Items.Add("No networks in range were found. Press Look again in a few seconds."); }
        }

        void ScanNow() { Refill(); }

        void ConnectNow()
        {
            if (networks.SelectedIndex < 0 || networks.SelectedIndex >= found.Count) { return; }
            WifiNetwork n = found[networks.SelectedIndex];
            Cursor = Cursors.WaitCursor;
            Enabled = false;
            string problem;
            try { problem = Wifi.Connect(n, password.Text); } catch (Exception e) { problem = e.Message; } finally { Enabled = true; Cursor = Cursors.Default; }
            password.Text = "";
            wifiNote.ForeColor = problem == "" ? Theme.Good : Theme.Bad;
            wifiNote.Text = problem == "" ? "Connected to " + n.Name + "." : problem;
            System.Threading.Thread.Sleep(problem == "" ? 3000 : 0);
            addresses.Text = Wifi.Addresses();
        }

        void MapNow()
        {
            string path = share.Text.Trim().TrimEnd('\\');
            if (!Regex.IsMatch(path, @"^\\\\[^\\/:*?""<>|]+\\[^\\/:*?""<>|]+$")) { shareNote.ForeColor = Theme.Bad; shareNote.Text = "Type the folder as \\\\server\\share (the share itself, not a folder inside it)."; return; }
            Cursor = Cursors.WaitCursor;
            try
            {
                // The password goes to net.exe on its input, not its command line ("*" makes it ask).
                System.Diagnostics.ProcessStartInfo start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "net.exe"), "use \"" + path + "\" * /user:\"" + user.Text.Trim().Replace("\"", "") + "\"");
                start.UseShellExecute = false; start.CreateNoWindow = true; start.RedirectStandardInput = true; start.RedirectStandardOutput = true; start.RedirectStandardError = true;
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(start))
                {
                    p.StandardInput.WriteLine(sharePassword.Text);
                    p.StandardInput.Close();
                    string said = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(30000);
                    bool ok = p.HasExited && p.ExitCode == 0;
                    shareNote.ForeColor = ok ? Theme.Good : Theme.Bad;
                    shareNote.Text = ok ? "Connected. Use " + path + "\\<folder> as the folder in Save an image or Restore an image." : "Not connected: " + Run.Tail(said.Replace("\r", " ").Replace("\n", " "), 220);
                }
            }
            catch (Exception e) { shareNote.ForeColor = Theme.Bad; shareNote.Text = e.Message; }
            finally { sharePassword.Text = ""; Cursor = Cursors.Default; }
        }
    }
}
