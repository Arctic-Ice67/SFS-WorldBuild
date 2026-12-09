using System;
using System.IO;

namespace WorldBuildMod
{
    internal static class Log
    {
        private static string _path;
        private static readonly object _lock = new object();

        public static void Init(string folder)
        {
            try
            {
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);
                _path = Path.Combine(folder, "WorldBuild.log");
                File.WriteAllText(_path, "=== WorldBuild " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\r\n");
            }
            catch
            {
                _path = null;
            }
        }

        public static void Info(string msg)
        {
            Write("INFO ", msg);
        }

        public static void Error(string msg)
        {
            Write("ERROR", msg);
        }

        private static void Write(string level, string msg)
        {
            if (string.IsNullOrEmpty(_path)) return;
            try
            {
                lock (_lock)
                {
                    File.AppendAllText(_path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + level + " " + msg + "\r\n");
                }
            }
            catch { }
        }
    }
}
