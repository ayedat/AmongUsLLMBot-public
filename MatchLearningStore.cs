using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AmongUsLLMBot
{
    public class MatchLessonEntry
    {
        public string Timestamp { get; set; } = "";
        public string Role { get; set; } = "";
        public string Map { get; set; } = "";
        public string Result { get; set; } = ""; // "Win" or "Loss"
        public string Reason { get; set; } = "";
        public string Impostors { get; set; } = "";
        public string Lesson { get; set; } = "";
    }

    public static class MatchLearningStore
    {
        private static readonly object LockObj = new object();
        private static readonly string StorePath = Path.Combine(BepInEx.Paths.ConfigPath, "AmongUsLLMBot_lessons.json");
        private static List<MatchLessonEntry> _entries;
        private const int MaxEntries = 15;

        private static void EnsureLoaded()
        {
            if (_entries != null) return;
            try
            {
                if (File.Exists(StorePath))
                {
                    string json = File.ReadAllText(StorePath, Encoding.UTF8);
                    _entries = JsonSerializer.Deserialize<List<MatchLessonEntry>>(json) ?? new List<MatchLessonEntry>();
                    return;
                }
            }
            catch { }
            _entries = new List<MatchLessonEntry>();
        }

        private static void SaveUnsafe()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StorePath) ?? ".");
                string json = JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(StorePath, json, Encoding.UTF8);
            }
            catch { }
        }

        public static void AddLesson(MatchLessonEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.Lesson)) return;
            lock (LockObj)
            {
                EnsureLoaded();
                _entries.Add(entry);
                while (_entries.Count > MaxEntries)
                    _entries.RemoveAt(0);
                SaveUnsafe();
            }
        }

        public static void ClearLessons()
        {
            lock (LockObj)
            {
                _entries = new List<MatchLessonEntry>();
                SaveUnsafe();
            }
        }

        public static MatchLessonEntry[] GetSnapshot()
        {
            lock (LockObj)
            {
                EnsureLoaded();
                return _entries.ToArray();
            }
        }

        public static (int Wins, int Losses) GetRecord()
        {
            lock (LockObj)
            {
                EnsureLoaded();
                int w = _entries.Count(e => string.Equals(e.Result, "Win", StringComparison.OrdinalIgnoreCase));
                int l = _entries.Count(e => string.Equals(e.Result, "Loss", StringComparison.OrdinalIgnoreCase));
                return (w, l);
            }
        }

        public static string GetLessonsPromptBlock()
        {
            lock (LockObj)
            {
                EnsureLoaded();
                if (_entries.Count == 0) return "";
                var recent = _entries.Skip(Math.Max(0, _entries.Count - 8)).ToArray();
                var sb = new StringBuilder();
                sb.AppendLine("\nLESSONS LEARNED FROM YOUR PREVIOUS MATCHES (apply these!):");
                foreach (var e in recent)
                {
                    sb.AppendLine($"- [{e.Role} on {e.Map} -> {e.Result}] {e.Lesson}");
                }
                return sb.ToString();
            }
        }
    }
}
