using System;
using System.IO;

namespace ZAN.Mod
{
    /// <summary>BepInEx/ZAN.log: what happened with the connection, with times. Holds this start of the game, ZAN-prev.log the one before.</summary>
    internal sealed class LogFile : IDisposable
    {
        private const int MostLines = 50_000;

        private readonly object gate = new object();
        private StreamWriter writer;
        private int lines;

        public LogFile(string path)
        {
            try
            {
                string before = Path.Combine(Path.GetDirectoryName(path), "ZAN-prev.log");
                if (File.Exists(path)) { File.Delete(before); File.Move(path, before); }
                // Others may read along while the game runs.
                writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
                Write("Times are UTC, the same as in the relay's log");
            }
            catch (Exception) { writer = null; } // logging must never stop the mod
        }

        public void Write(string text)
        {
            lock (gate)
            {
                if (writer == null) return;
                try
                {
                    if (++lines > MostLines) { writer.WriteLine("Too many lines, the rest is left out"); Close(); return; }
                    writer.WriteLine($"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} {text}");
                }
                catch (Exception) { writer = null; }
            }
        }

        private void Close() { writer?.Dispose(); writer = null; }
        public void Dispose() { lock (gate) try { Close(); } catch (Exception) { writer = null; } }
    }
}
