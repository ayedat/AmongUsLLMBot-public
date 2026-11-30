using System;
using System.Collections.Generic;

namespace AmongUsLLMBot
{
    public static class RoundMemory
    {
        private static readonly object LockObj = new object();
        private static readonly Queue<string> RecentChat = new Queue<string>();
        private static readonly Queue<string> WitnessEvents = new Queue<string>();
        private static readonly List<string> MeetingHistory = new List<string>();
        private static readonly List<string> ThoughtHistory = new List<string>();
        private static readonly Dictionary<string, (string Room, string Side, float SeenTime)> LastRoomSeen = new Dictionary<string, (string, string, float)>();
        private static readonly Dictionary<string, List<(string Loc, string Heading, float SeenTime)>> PlayerTrails = new Dictionary<string, List<(string, string, float)>>();
        private static readonly Dictionary<string, (string Companions, float SeenTime)> LastSeenWith = new Dictionary<string, (string, float)>();
        private static readonly HashSet<string> HardCleared = new HashSet<string>();
        private static readonly List<string> MyRoomTrail = new List<string>();
        private static readonly Dictionary<string, string> SuspectBoard = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<byte> DeadAtLastMeeting = new HashSet<byte>();
        private static readonly List<string> DiedThisRound = new List<string>();
        private static readonly HashSet<byte> SpokeThisMeeting = new HashSet<byte>();

        public static string RoomBeforeMeeting { get; private set; } = "Cafeteria";
        public static string SideBeforeMeeting { get; private set; } = "Center";
        public static string CurrentMeetingInfo { get; set; } = "";
        public static float RoundStartTime { get; set; }

        private const int MaxChat = 50;
        private const int MaxEvents = 18;
        private const int MaxThoughts = 25;

        // Session stats (persist across matches)
        public static int SessionTasksCompleted { get; set; }
        public static int SessionKills { get; set; }
        public static int SessionReports { get; set; }
        public static int SessionMeetings { get; set; }

        public static bool HasVotedThisMeeting { get; set; }
        public static int ChatCountThisMeeting { get; set; }
        public static float LastChatTime { get; set; }
        public static float MeetingStartTime { get; set; }

        public static void ResetForNewMatch()
        {
            lock (LockObj)
            {
                RecentChat.Clear();
                WitnessEvents.Clear();
                MeetingHistory.Clear();
                ThoughtHistory.Clear();
                LastRoomSeen.Clear();
                PlayerTrails.Clear();
                LastSeenWith.Clear();
                HardCleared.Clear();
                MyRoomTrail.Clear();
                SuspectBoard.Clear();
                DeadAtLastMeeting.Clear();
                DiedThisRound.Clear();
                SpokeThisMeeting.Clear();
                RoomBeforeMeeting = "Cafeteria";
                SideBeforeMeeting = "Center";
                CurrentMeetingInfo = "";
                HasVotedThisMeeting = false;
                ChatCountThisMeeting = 0;
                LastChatTime = 0f;
                MeetingStartTime = 0f;
                RoundStartTime = UnityEngine.Time.time;
            }
        }

        public static void OnMeetingStart(float now)
        {
            lock (LockObj)
            {
                HasVotedThisMeeting = false;
                ChatCountThisMeeting = 0;
                MeetingStartTime = now;
                SpokeThisMeeting.Clear();
            }
        }

        public static void OnMeetingEnd(string summary)
        {
            lock (LockObj)
            {
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    MeetingHistory.Add(summary);
                    if (MeetingHistory.Count > 6)
                        MeetingHistory.RemoveAt(0);
                }
                HasVotedThisMeeting = true;
                RoundStartTime = UnityEngine.Time.time;
            }
        }

        public static void RecordMeetingSpeaker(byte playerId)
        {
            lock (LockObj) { SpokeThisMeeting.Add(playerId); }
        }

        public static bool HasSpokenThisMeeting(byte playerId)
        {
            lock (LockObj) { return SpokeThisMeeting.Contains(playerId); }
        }

        public static void RecordChat(string senderLabel, string message)
        {
            lock (LockObj)
            {
                RecentChat.Enqueue($"{senderLabel}: {message}");
                while (RecentChat.Count > MaxChat)
                    RecentChat.Dequeue();
            }
        }

        public static void RecordEvent(string evt)
        {
            if (string.IsNullOrWhiteSpace(evt)) return;
            lock (LockObj)
            {
                if (WitnessEvents.Count > 0)
                {
                    string last = null;
                    foreach (var item in WitnessEvents) last = item;
                    if (last == evt) return;
                }

                WitnessEvents.Enqueue(evt);
                while (WitnessEvents.Count > MaxEvents)
                    WitnessEvents.Dequeue();
            }
        }

        public static void RecordThought(string thought)
        {
            if (string.IsNullOrWhiteSpace(thought)) return;
            lock (LockObj)
            {
                ThoughtHistory.Add(thought.Trim());
                if (ThoughtHistory.Count > MaxThoughts)
                    ThoughtHistory.RemoveAt(0);
            }
        }

        public static void RecordMyPosition(string room, string side)
        {
            if (string.IsNullOrWhiteSpace(room) || room == "Lobby") return;
            lock (LockObj)
            {
                RoomBeforeMeeting = room;
                SideBeforeMeeting = side;
                if (room != "Hallway" && (MyRoomTrail.Count == 0 || MyRoomTrail[MyRoomTrail.Count - 1] != room))
                {
                    MyRoomTrail.Add(room);
                    if (MyRoomTrail.Count > 6)
                        MyRoomTrail.RemoveAt(0);
                }
            }
        }

        public static string GetMyRoomTrailSummary()
        {
            lock (LockObj)
            {
                return MyRoomTrail.Count == 0 ? RoomBeforeMeeting : string.Join(" -> ", MyRoomTrail);
            }
        }

        public static void RecordPlayerRoom(string playerLabel, string room, string mapSide, float now, string heading = "", string companions = "")
        {
            if (string.IsNullOrWhiteSpace(playerLabel) || string.IsNullOrWhiteSpace(room)) return;
            lock (LockObj)
            {
                LastRoomSeen[playerLabel] = (room, mapSide, now);

                if (!PlayerTrails.TryGetValue(playerLabel, out var trail))
                {
                    trail = new List<(string, string, float)>();
                    PlayerTrails[playerLabel] = trail;
                }
                if (trail.Count > 0 && trail[trail.Count - 1].Loc == room)
                {
                    trail[trail.Count - 1] = (room, heading ?? "", now);
                }
                else
                {
                    trail.Add((room, heading ?? "", now));
                    if (trail.Count > 4)
                        trail.RemoveAt(0);
                }

                if (!string.IsNullOrWhiteSpace(companions))
                    LastSeenWith[playerLabel] = (companions, now);
            }
        }

        public static Dictionary<string, string> GetMapSideTrackerSnapshot(float now)
        {
            var result = new Dictionary<string, string>();
            lock (LockObj)
            {
                foreach (var kv in LastRoomSeen)
                {
                    int ago = Math.Max(0, (int)Math.Round(now - kv.Value.SeenTime));
                    if (ago > 90) continue;

                    string trailStr = kv.Value.Room;
                    string headingStr = "";
                    if (PlayerTrails.TryGetValue(kv.Key, out var trail) && trail.Count > 0)
                    {
                        var locs = new List<string>();
                        foreach (var step in trail)
                        {
                            if (now - step.SeenTime <= 90f)
                                locs.Add(step.Loc);
                        }
                        if (locs.Count > 0)
                            trailStr = string.Join(" -> ", locs);
                        headingStr = trail[trail.Count - 1].Heading;
                    }

                    string withStr = "";
                    if (LastSeenWith.TryGetValue(kv.Key, out var comp) && (now - comp.SeenTime) <= 60f)
                        withStr = $" | with: {comp.Companions}";

                    string hPart = !string.IsNullOrWhiteSpace(headingStr) ? $", {headingStr}" : "";
                    result[kv.Key] = $"{kv.Value.Side} side: {trailStr} ({ago}s ago{hPart}){withStr}";
                }
            }
            return result;
        }

        public static List<string> GetRecentPlayersInRoom(string room, float now, float maxAgeSeconds = 18f)
        {
            var matches = new List<string>();
            if (string.IsNullOrWhiteSpace(room)) return matches;
            lock (LockObj)
            {
                foreach (var kv in LastRoomSeen)
                {
                    if (kv.Value.Room.Equals(room, StringComparison.OrdinalIgnoreCase) && (now - kv.Value.SeenTime) <= maxAgeSeconds)
                    {
                        int ago = (int)Math.Round(now - kv.Value.SeenTime);
                        matches.Add($"{kv.Key} ({ago}s ago)");
                    }
                }
            }
            return matches;
        }

        public static void RecordHardClear(string playerLabel, string visualName)
        {
            if (string.IsNullOrWhiteSpace(playerLabel)) return;
            bool added;
            lock (LockObj)
            {
                added = HardCleared.Add(playerLabel);
            }
            if (added)
                RecordEvent($"HARD CLEARED: {playerLabel} did visual task ({visualName}) in front of me!");
        }

        public static string[] GetHardClearedSnapshot()
        {
            lock (LockObj)
            {
                var arr = new string[HardCleared.Count];
                HardCleared.CopyTo(arr);
                return arr;
            }
        }

        public static void UpdateSuspectBoard(Dictionary<string, string> updates)
        {
            if (updates == null || updates.Count == 0) return;
            lock (LockObj)
            {
                foreach (var kv in updates)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        SuspectBoard[kv.Key.Trim()] = kv.Value.Trim();
                }
            }
        }

        public static Dictionary<string, string> GetSuspectBoardSnapshot()
        {
            lock (LockObj) return new Dictionary<string, string>(SuspectBoard);
        }

        public static void SnapshotDeathsForMeeting()
        {
            lock (LockObj)
            {
                DiedThisRound.Clear();
                if (PlayerControl.AllPlayerControls == null) return;
                foreach (var p in PlayerControl.AllPlayerControls)
                {
                    if (p == null || p.Data == null) continue;
                    if (p.Data.IsDead && DeadAtLastMeeting.Add(p.PlayerId))
                    {
                        DiedThisRound.Add(ColorHelper.GetPlayerLabel(p));
                    }
                }
            }
        }

        public static string[] GetDiedThisRoundSnapshot()
        {
            lock (LockObj) return DiedThisRound.ToArray();
        }

        public static string[] GetChatSnapshot() { lock (LockObj) return RecentChat.ToArray(); }
        public static string[] GetEventsSnapshot() { lock (LockObj) return WitnessEvents.ToArray(); }
        public static string[] GetMeetingHistorySnapshot() { lock (LockObj) return MeetingHistory.ToArray(); }
        public static string[] GetThoughtsSnapshot() { lock (LockObj) return ThoughtHistory.ToArray(); }
    }
}
