using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DiskTools
{
    /// <summary>Where a job is up to. Written to a JSON file after every change so the window and a remote page can both follow it.</summary>
    public class Status
    {
        public string Job = "";
        public string State = "running";
        public string Phase = "";
        public int Percent;
        public double MbPerSecond;
        public int SecondsLeft = -1;
        public string Message = "";
        public bool TargetChanged;
        public long ToRescue, Rescued, Unreadable;
        public int Dropouts;
        public string Started = DateTime.Now.ToString("s");
        public string Updated = "";
        public List<string> Log = new List<string>();
        public List<string> Report = new List<string>();

        string path;

        public event Action Changed;

        Timer heartbeat;
        readonly object saving = new object();

        /// <summary>Keep the file fresh once a minute while the job runs, so a watcher can tell "still working" from "died".</summary>
        public void SaveTo(string file)
        {
            path = file;
            Save();
            heartbeat = new Timer(delegate(object ignored) { if (State == "running") { Save(); } }, null, 60000, 60000);
        }

        /// <summary>
        /// JSON with every character outside plain ASCII written as \uXXXX. Whatever reads it (PowerShell, ssh,
        /// a console in any code page) then cannot mangle a middle dot or an accented letter.
        /// </summary>
        public static string Ascii(string json)
        {
            StringBuilder b = null;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (c > 126)
                {
                    if (b == null) { b = new StringBuilder(json.Length + 64); b.Append(json, 0, i); }
                    b.Append("\\u").Append(((int)c).ToString("x4"));
                }
                else if (b != null) { b.Append(c); }
            }
            return b == null ? json : b.ToString();
        }

        public void Note(string line)
        {
            lock (Log)
            {
                Log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + line);
                if (Log.Count > 400) { Log.RemoveRange(0, Log.Count - 400); }
            }
            Save();
        }

        public void Step(string phase, int percent)
        {
            Phase = phase;
            Percent = percent;
            Note(phase);
        }

        public void Save()
        {
            Updated = DateTime.Now.ToString("s");
            if (path != null)
            {
                // The heartbeat and the job can both get here at once; one writer at a time.
                lock (saving)
                {
                    try
                    {
                        string json;
                        lock (Log) { json = Ascii(new JavaScriptSerializer().Serialize(this)); }
                        string temp = path + ".tmp";
                        File.WriteAllText(temp, json, new UTF8Encoding(false));
                        if (File.Exists(path)) { File.Delete(path); }
                        File.Move(temp, path);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            Action handler = Changed;
            if (handler != null) { handler(); }
        }
    }

    /// <summary>The result of running one Windows command.</summary>
    public class Ran
    {
        public int Code;
        public string Output = "";
        public bool Ok { get { return Code == 0; } }
    }

    /// <summary>Runs Windows' own tools (diskpart, bcdboot, reagentc, reg) and keeps what they said.</summary>
    public static class Run
    {
        public static Ran Tool(string file, string arguments, Status status)
        {
            ProcessStartInfo start = new ProcessStartInfo(file, arguments);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            StringBuilder output = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = start;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (output) { output.AppendLine(e.Data); } } };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) { lock (output) { output.AppendLine(e.Data); } } };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                Ran ran = new Ran();
                ran.Code = p.ExitCode;
                ran.Output = output.ToString().Trim();
                if (status != null)
                {
                    status.Note("> " + Path.GetFileName(file) + " " + arguments + " = " + ran.Code);
                    if (!ran.Ok) { status.Note(Tail(ran.Output, 600)); }
                }
                return ran;
            }
        }

        /// <summary>Run a diskpart script. Throws with diskpart's own words when it fails.</summary>
        public static string Diskpart(string script, Status status)
        {
            string file = Path.Combine(Path.GetTempPath(), "disktools-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, script, Encoding.ASCII);
            try
            {
                if (status != null) { status.Note("diskpart: " + script.Replace("\r\n", " | ").Trim(' ', '|')); }
                Ran ran = Tool(Environment.SystemDirectory + @"\diskpart.exe", "/s \"" + file + "\"", null);
                if (!ran.Ok) { throw new InvalidOperationException("diskpart stopped: " + Tail(ran.Output, 500)); }
                return ran.Output;
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }

        public static string Tail(string text, int length)
        {
            text = text.Trim();
            return text.Length <= length ? text : text.Substring(text.Length - length);
        }

        /// <summary>Wait until a drive letter answers, for up to the given seconds.</summary>
        public static bool WaitForDrive(char letter, int seconds)
        {
            for (int i = 0; i < seconds * 4; i++)
            {
                try { if (new DriveInfo(letter.ToString()).IsReady) { return true; } }
                catch (IOException) { }
                Thread.Sleep(250);
            }
            return false;
        }

        /// <summary>Drive letters nothing is using, from Z downwards.</summary>
        public static List<char> FreeLetters()
        {
            HashSet<char> used = new HashSet<char>();
            foreach (DriveInfo d in DriveInfo.GetDrives()) { used.Add(char.ToUpperInvariant(d.Name[0])); }
            List<char> free = new List<char>();
            for (char c = 'Z'; c >= 'D'; c--) { if (!used.Contains(c)) { free.Add(c); } }
            return free;
        }
    }
}
