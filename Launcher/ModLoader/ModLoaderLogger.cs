using FrostySdk.Interfaces;
using Newtonsoft.Json;
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Cypress.ModLoader
{
    internal sealed class ModLoaderLogger : ILogger
    {
        private readonly StreamWriter m_file;
        private readonly object m_lock = new object();
        private string m_stage = "Preparing";
        private double m_base = 2;
        private double m_span = 3;
        private double m_lastOverall = -1;
        private double m_lastReported = -1;
        private string m_lastStage = "";

        public double Overall { get; private set; }
        public bool Indeterminate { get; private set; }

        public ModLoaderLogger(string logPath)
        {
            if (!string.IsNullOrEmpty(logPath))
            {
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                m_file = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
                m_file.AutoFlush = true;
            }
            Emit(new { type = "status", stage = "Preparing", message = "Preparing mod loader" });
        }

        public void Log(string text, params object[] vars) => Write("info", Format(text, vars));
        public void LogWarning(string text, params object[] vars) => Write("warn", Format(text, vars));
        public void LogError(string text, params object[] vars) => Write("error", Format(text, vars));

        private static string Format(string text, object[] vars)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            try
            {
                return (vars == null || vars.Length == 0) ? text : string.Format(CultureInfo.InvariantCulture, text, vars);
            }
            catch
            {
                return text;
            }
        }

        private void Write(string level, string message)
        {
            if (message == null)
                message = "";
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " [" + level + "] " + message;
                lock (m_lock)
                {
                    m_file?.WriteLine(line);
                }
            }
            catch
            {
            }

            if (message.StartsWith("progress:", StringComparison.OrdinalIgnoreCase))
            {
                double raw;
                if (double.TryParse(message.Substring("progress:".Length).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out raw)
                    || double.TryParse(message.Substring("progress:".Length).Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out raw))
                {
                    ReportProgress(m_stage, m_base + (m_span * Math.Max(0, Math.Min(100, raw)) / 100.0), Indeterminate);
                }
                return;
            }

            string stage = message;
            if (message == "Launching")
                SetStage("Preparing", 2, 3, false);
            else if (message == "Loading pvz2.cache")
                SetStage("Loading game data", 10, 10, true);
            else if (message == "Loading Mods")
                SetStage("Loading mods", 20, 12, false);
            else if (message.StartsWith("Loading Mods (", StringComparison.Ordinal))
                SetStage("Loading mods", 20, 12, false);
            else if (message == "Applying Handlers")
                SetStage("Applying handlers", 35, 8, false);
            else if (message == "Cleaning Up ModData")
                SetStage("Preparing ModData", 43, 2, false);
            else if (message == "Creating ModData links" || message == "Updating ModData links")
                SetStage("Creating ModData links", 44, 2, false);
            else if (message == "Applying Mods")
                SetStage("Applying mods", 45, 42, false);
            else if (message == "Writing Archive Data")
                SetStage("Writing archives", 88, 8, false);
            else if (message == "Writing Manifest")
                SetStage("Writing manifest", 96, 2, false);
            else if (message == "Done")
                SetStage("Finalizing", 99, 1, false);
            else
            {
                foreach (string marker in new[] { "Loading Mods (", "Applying Handlers", "Cleaning Up ModData", "Applying Mods", "Writing Archive Data", "Writing Manifest" })
                {
                    if (message.Contains(marker))
                    {
                        stage = marker;
                        break;
                    }
                }
            }

            Emit(new { type = "log", level, message, stage = m_stage, percent = Math.Round(Overall, 1) });
        }

        private void SetStage(string stage, double start, double span, bool indeterminate)
        {
            m_stage = stage;
            m_base = start;
            m_span = span;
            Indeterminate = indeterminate;
            bool stageChanged = stage != m_lastStage;
            m_lastStage = stage;
            if (stageChanged)
                Emit(new { type = "progress", stage = m_stage, percent = Math.Round(Math.Max(m_lastOverall, start), 1), indeterminate });
            ReportProgress(m_stage, Math.Max(m_lastOverall, start), indeterminate);
        }

        public void ReportProgress(string stage, double overall, bool indeterminate)
        {
            overall = Math.Max(0, Math.Min(100, overall));
            if (overall < m_lastOverall)
                overall = m_lastOverall;
            m_lastOverall = overall;
            Overall = overall;
            if (stage != m_stage)
                m_stage = stage;

            if (indeterminate == Indeterminate && Math.Abs(overall - m_lastReported) < 0.5 && stage == m_lastStage)
                return;

            m_lastReported = overall;
            Emit(new { type = "progress", stage = m_stage, percent = Math.Round(overall, 1), indeterminate });
        }

        public void Complete(string message)
        {
            m_stage = "Done";
            Overall = 100;
            Indeterminate = false;
            Emit(new { type = "progress", stage = "Done", percent = 100.0, indeterminate = false });
            Emit(new { type = "done", success = true, message = message ?? "ModData built" });
        }

        public void Fail(string message)
        {
            Emit(new { type = "error", message = message ?? "ModData build failed" });
        }

        public void Emit(object payload)
        {
            string json = JsonConvert.SerializeObject(payload);
            lock (m_lock)
            {
                Console.Out.WriteLine(json);
                Console.Out.Flush();
            }
        }
    }
}
