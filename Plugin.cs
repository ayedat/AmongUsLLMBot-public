using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AmongUsLLMBot
{
    [BepInPlugin("com.user.amongusllmbot", "AmongUsLLMBot", "1.0.0")]
    public class Plugin : BasePlugin
    {
        internal static ManualLogSource Logger;
        internal static ConfigEntry<bool> BotEnabled;
        internal static ConfigEntry<bool> AllowChat;
        internal static ConfigEntry<bool> AllowVote;
        internal static ConfigEntry<bool> AllowMove;
        internal static ConfigEntry<bool> AllowReport;
        internal static ConfigEntry<bool> AllowImpostorActions;
        internal static ConfigEntry<bool> AllowLobbyChat;
        internal static ConfigEntry<bool> HybridMeetingSonnet;
        internal static ConfigEntry<string> Personality;
        internal static ConfigEntry<string> CustomStrategy;
        internal static ConfigEntry<string> ProviderMode;
        internal static ConfigEntry<string> ClaudeCliPath;
        internal static ConfigEntry<string> AgyCliPath;
        internal static ConfigEntry<string> CodexCliPath;
        internal static ConfigEntry<string> EndpointUrl;
        internal static ConfigEntry<string> ApiFormat;
        internal static ConfigEntry<string> ModelName;
        internal static ConfigEntry<string> ApiKey;
        internal static ConfigEntry<float> DecisionInterval;
        internal static ConfigEntry<KeyCode> ToggleKey;
        internal static ConfigEntry<KeyCode> MenuToggleKey;


        internal static readonly LlmClient Llm = new LlmClient();
        private static readonly ConcurrentQueue<Action> MainThreadQueue = new ConcurrentQueue<Action>();
        private static readonly System.Random Rng = new System.Random();

        internal static bool IsThinking => _requestInFlight;
        internal static string LastStatusMessage = "Waiting for game...";
        internal static string CurrentActivity = "Idle";
        internal static string LastFullThought = "No thoughts yet — enable the bot in a match!";

        private static float _timer;
        private static float _sightingTimer;
        private static float _adminIntelTimer;
        private static float _vitalsTimer;
        private static float _reflexTimer;
        private static readonly HashSet<byte> KnownDeadIds = new HashSet<byte>();
        private static float _idleAutoTimer;
        private static float _lobbyWanderTimer;
        private static bool _requestInFlight;

        // Movement & goal state
        private static Vector2? _moveTarget;
        private static string _pendingGoal = ""; // "task", "sabotage", "emergency", "kill", "flee", "lobby"
        private static PlayerTask _activeTaskTarget;
        private static PlayerControl _killTarget;
        private static PlayerControl _tailTarget;
        private static Vector2? _recheckRoomPos;
        private static string _recheckRoomName = "";
        private static float _recheckWaitTimer;
        private static float _consoleStandTimer; // Natural pause while "doing" or "faking" a task
        private static PlayerTask _pendingCompleteTask;
        private static bool _pendingFakeTask;
        private static bool _isScanning;

        // Track our own recent kill location so Impostor never walks back to the body!
        private static Vector2? _lastKillPos;
        private static float _lastKillTime;

        // Track tasks that couldn't be reached so we don't loop on them
        private static readonly HashSet<uint> SkippedTaskIds = new HashSet<uint>();

        public override void Load()
        {
            Logger = Log;

            BotEnabled = Config.Bind("General", "BotEnabled", false, "Enable or disable the LLM bot.");
            ToggleKey = Config.Bind("General", "ToggleKey", KeyCode.F8, "Hotkey to toggle the bot on/off in-game.");
            MenuToggleKey = Config.Bind("General", "MenuToggleKey", KeyCode.F9, "Hotkey to show/hide the in-game menu.");
            DecisionInterval = Config.Bind("General", "DecisionIntervalSeconds", 2.0f, "Seconds between Claude LLM decisions.");
            Personality = Config.Bind("General", "Personality", "Detective", "Bot personality: Detective, Chill, Aggressive, Sus.");
            CustomStrategy = Config.Bind("General", "CustomStrategy", "", "Optional persistent strategy note for Claude (e.g. 'stick with Pink').");

            AllowChat = Config.Bind("Features", "AllowChat", true, "Allow the bot to send chat messages.");
            AllowVote = Config.Bind("Features", "AllowVote", true, "Allow the bot to vote in meetings.");
            AllowMove = Config.Bind("Features", "AllowMove", true, "Allow the bot to move and complete tasks.");
            AllowReport = Config.Bind("Features", "AllowReport", true, "Allow the bot to report dead bodies.");
            AllowImpostorActions = Config.Bind("Features", "AllowImpostorActions", true, "Allow Impostor kill/vent/sabotage actions.");
            AllowLobbyChat = Config.Bind("Features", "AllowLobbyChat", false, "Allow chatting while in the pre-game lobby.");
            HybridMeetingSonnet = Config.Bind("LLM", "HybridMeetingSonnet", true, "Automatically use Sonnet during meetings for sharper social deduction while using Haiku outside meetings.");

            ProviderMode = Config.Bind("LLM", "ProviderMode", "AgyCli", "Use 'AgyCli' (signed-in Antigravity CLI), 'ClaudeCli' (signed-in Claude CLI), 'CodexCli' (signed-in OpenAI Codex CLI), or 'Http' (API / Ollama / any compatible endpoint).");
            ClaudeCliPath = Config.Bind("LLM", "ClaudeCliPath", "claude.exe", "Path to claude.exe when ProviderMode is ClaudeCli.");
            AgyCliPath = Config.Bind("LLM", "AgyCliPath", "agy.exe", "Path to agy.exe when ProviderMode is AgyCli.");
            CodexCliPath = Config.Bind("LLM", "CodexCliPath", "codex.exe", "Path to codex.exe when ProviderMode is CodexCli. If not found, 'codex' is resolved from PATH.");
            ModelName = Config.Bind("LLM", "ModelName", "gemini-3.8-flash-low", "Model slug (e.g. 'gemini-3.8-flash-low', 'gemini-4-neon-low' for AgyCli; 'haiku', 'sonnet' for ClaudeCli; 'gpt-5-codex' or similar for CodexCli; any model id for Http).");
            EndpointUrl = Config.Bind("LLM", "EndpointUrl", "https://api.anthropic.com/v1/messages", "Used only when ProviderMode is Http. Anthropic Messages URL, or any OpenAI-compatible chat completions URL (e.g. https://api.openai.com/v1/chat/completions, http://localhost:11434/v1/chat/completions).");
            ApiFormat = Config.Bind("LLM", "ApiFormat", "Auto", "Used only when ProviderMode is Http. 'Auto' picks Anthropic when the URL contains anthropic.com, otherwise OpenAI format. Or force 'Anthropic' or 'OpenAI'.");
            ApiKey = Config.Bind("LLM", "ApiKey", "", "Used only when ProviderMode is Http. Leave empty to read ANTHROPIC_API_KEY (Anthropic) or OPENAI_API_KEY (OpenAI format) from the environment.");


            ClassInjector.RegisterTypeInIl2Cpp<BotMenu>();
            AddComponent<BotMenu>();

            var harmony = new Harmony("com.user.amongusllmbot");
            harmony.PatchAll();
            Logger.LogInfo($"AmongUsLLMBot loaded! Mode: {ProviderMode.Value} | Model: {ModelName.Value}");
        }

        internal static void TickFromBotMenu()
        {
            while (MainThreadQueue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Logger?.LogWarning($"Action error: {ex.Message}"); }
            }

            if (Input.GetKeyDown(ToggleKey.Value))
                ToggleBot();
        }

        internal static void ToggleBot()
        {
            BotEnabled.Value = !BotEnabled.Value;
            if (!BotEnabled.Value)
            {
                ClearMoveGoal();
                CurrentActivity = "Paused";
            }
            else
            {
                _timer = DecisionInterval.Value;
                CurrentActivity = "Starting...";
            }
            LastStatusMessage = BotEnabled.Value ? "Bot enabled." : "Bot disabled.";
            Logger.LogInfo($"AmongUsLLMBot toggled: {(BotEnabled.Value ? "ON" : "OFF")}");
        }

        internal static void TriggerImmediateDecision(string reason)
        {
            if (!BotEnabled.Value) return;
            _timer = DecisionInterval.Value + 10f;
            Logger.LogInfo($"[Instant Trigger] {reason}");
        }

        private static void ClearMoveGoal()
        {
            if (_isScanning && PlayerControl.LocalPlayer != null)
            {
                try { PlayerControl.LocalPlayer.RpcSetScanner(false); } catch { }
                _isScanning = false;
            }
            _moveTarget = null;
            _pendingGoal = "";
            _activeTaskTarget = null;
            _killTarget = null;
            _tailTarget = null;
            _recheckRoomPos = null;
            _recheckRoomName = "";
            _recheckWaitTimer = 0f;
            _consoleStandTimer = 0f;
            _pendingCompleteTask = null;
            _pendingFakeTask = false;
            Navigator.ResetStuck();
        }

        private static readonly object InfluencerLabelLock = new object();
        private static Dictionary<string, string> _influencerLabels;
        private static readonly HashSet<string> _influencerLabelInFlight = new HashSet<string>();
        private static readonly string InfluencerLabelPath = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "AmongUsLLMBot_influencer_labels.json");
        private static readonly string InfluencerCacheDir = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "influencer_cache");

        private static string GetCachedInfluencerLabel(string spriteName)
        {
            if (string.IsNullOrWhiteSpace(spriteName)) return "";
            lock (InfluencerLabelLock)
            {
                if (_influencerLabels == null)
                {
                    try
                    {
                        if (System.IO.File.Exists(InfluencerLabelPath))
                            _influencerLabels = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(InfluencerLabelPath)) ?? new Dictionary<string, string>();
                        else
                            _influencerLabels = new Dictionary<string, string>();
                    }
                    catch { _influencerLabels = new Dictionary<string, string>(); }
                }
                return _influencerLabels.TryGetValue(spriteName, out var lbl) ? lbl : "";
            }
        }

        private static void SaveInfluencerLabel(string spriteName, string label)
        {
            if (string.IsNullOrWhiteSpace(spriteName) || string.IsNullOrWhiteSpace(label)) return;
            lock (InfluencerLabelLock)
            {
                _influencerLabels ??= new Dictionary<string, string>();
                _influencerLabels[spriteName] = label.Trim();
                try
                {
                    System.IO.File.WriteAllText(InfluencerLabelPath, System.Text.Json.JsonSerializer.Serialize(_influencerLabels, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
                catch { }
            }
        }

        private static string ExportSpriteToPng(Sprite sp, string spriteName)
        {
            try
            {
                if (sp == null || sp.texture == null) return "";
                System.IO.Directory.CreateDirectory(InfluencerCacheDir);
                string outPath = System.IO.Path.Combine(InfluencerCacheDir, spriteName + ".png");
                if (System.IO.File.Exists(outPath)) return outPath;

                var tex = sp.texture;
                Rect tr = sp.textureRect;
                int w = Math.Max(16, Math.Min(256, (int)tr.width));
                int h = Math.Max(16, Math.Min(256, (int)tr.height));

                var rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32);
                var prev = RenderTexture.active;
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;

                var crop = new Texture2D(w, h, TextureFormat.RGBA32, false);
                crop.ReadPixels(new Rect(tr.x, tex.height - tr.y - tr.height, w, h), 0, 0);
                crop.Apply(false);
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                var png = ImageConversion.EncodeToPNG(crop);
                UnityEngine.Object.Destroy(crop);
                if (png != null && png.Length > 0)
                {
                    System.IO.File.WriteAllBytes(outPath, (byte[])png);
                    return outPath;
                }
            }
            catch (Exception ex) { Logger?.LogWarning($"[Influencer] ExportSpriteToPng error: {ex.Message}"); }
            return "";
        }

        private static void DescribeInfluencerIconAsync(string spriteName, string pngPath)
        {
            lock (InfluencerLabelLock)
            {
                if (!_influencerLabelInFlight.Add(spriteName)) return;
            }
            string agyPath = AgyCliPath?.Value ?? "";
            _ = Task.Run(async () =>
            {
                try
                {
                    string exe = (!string.IsNullOrWhiteSpace(agyPath) && System.IO.File.Exists(agyPath))
                        ? agyPath
                        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
                    if (!System.IO.File.Exists(exe)) exe = "agy";

                    string prompt = $"View the image at {pngPath} and reply with ONLY 1 to 4 lowercase words naming what icon or object it depicts (for example: fire, knife, skull, vent, heart, angry face, red, trash). No punctuation or extra text.";
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = $"--output-format text --disable-slash-commands --model \"gemini-3.8-flash-low\" -p \"{prompt.Replace("\"", "'")}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = System.Text.Encoding.UTF8
                    };
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc == null) return;
                    string output = await proc.StandardOutput.ReadToEndAsync();
                    await Task.Run(() => proc.WaitForExit(15000));
                    string clean = (output ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                    if (clean.Length > 40) clean = clean.Substring(0, 40).Trim();
                    if (!string.IsNullOrWhiteSpace(clean))
                    {
                        SaveInfluencerLabel(spriteName, clean);
                        string msg = $"[Influencer Message] Ghost sent icon: '{clean}' ({spriteName})";
                        RoundMemory.RecordEvent(msg);
                        LastStatusMessage = msg;
                        Logger?.LogInfo($"[Influencer] Vision labeled {spriteName} => {clean}");
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Influencer] Vision label error: {ex.Message}");
                }
                finally
                {
                    lock (InfluencerLabelLock) _influencerLabelInFlight.Remove(spriteName);
                }
            });
        }

        [HarmonyPatch(typeof(SpiritGuideReceivedMessage), nameof(SpiritGuideReceivedMessage.SetImages))]
        public static class InfluencerReceivedPatch
        {
            public static void Postfix(Il2CppSystem.Collections.Generic.List<Sprite> receivedSprites)
            {
                try
                {
                    if (receivedSprites == null || receivedSprites.Count == 0) return;
                    var descriptions = new List<string>();
                    for (int i = 0; i < receivedSprites.Count; i++)
                    {
                        var sp = receivedSprites[i];
                        if (sp == null || string.IsNullOrWhiteSpace(sp.name)) continue;
                        string cached = GetCachedInfluencerLabel(sp.name);
                        if (!string.IsNullOrEmpty(cached))
                        {
                            descriptions.Add($"'{cached}'");
                        }
                        else
                        {
                            descriptions.Add(sp.name);
                            string pngPath = ExportSpriteToPng(sp, sp.name);
                            if (!string.IsNullOrEmpty(pngPath))
                                DescribeInfluencerIconAsync(sp.name, pngPath);
                        }
                    }
                    if (descriptions.Count > 0)
                    {
                        string msg = $"[Influencer Message] Ghost sent image hints: {string.Join(", ", descriptions)}";
                        RoundMemory.RecordEvent(msg);
                        LastStatusMessage = msg;
                        Logger?.LogInfo($"[Influencer] {msg}");
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Influencer] SetImages patch error: {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(AmongUsClient), nameof(AmongUsClient.OnGameEnd))]
        public static class MatchEndLearnPatch
        {
            public static void Postfix(EndGameResult endGameResult)
            {
                try
                {
                    if (!BotEnabled.Value) return;
                    var local = PlayerControl.LocalPlayer;
                    bool wasImpostor = local?.Data?.Role?.IsImpostor ?? false;
                    string roleName = local?.Data?.Role != null ? local.Data.Role.Role.ToString() : (wasImpostor ? "Impostor" : "Crewmate");
                    string reason = endGameResult != null ? endGameResult.GameOverReason.ToString() : "Unknown";
                    bool impWin = reason.Contains("Impostor", StringComparison.OrdinalIgnoreCase) || reason.Equals("CrewmateDisconnect", StringComparison.OrdinalIgnoreCase);
                    bool won = wasImpostor ? impWin : !impWin;
                    string resultStr = won ? "Win" : "Loss";

                    string mapName = ShipStatus.Instance != null ? ShipStatus.Instance.Type.ToString() : "Unknown";
                    var impList = new List<string>();
                    if (GameData.Instance != null && GameData.Instance.AllPlayers != null)
                    {
                        foreach (var p in GameData.Instance.AllPlayers)
                        {
                            if (p != null && p.Role != null && p.Role.IsImpostor)
                                impList.Add($"{p.PlayerName} ({ColorHelper.GetColorName(p.DefaultOutfit?.ColorId ?? -1)})");
                        }
                    }

                    var meetings = RoundMemory.GetMeetingHistorySnapshot();
                    var events = RoundMemory.GetEventsSnapshot();
                    string impsStr = impList.Count > 0 ? string.Join(", ", impList) : "Unknown";
                    string summary =
                        $"Role: {roleName} | Map: {mapName} | Result: {resultStr} ({reason}) | " +
                        $"Actual Impostors: {impsStr} | " +
                        $"Meeting votes: {(meetings.Length > 0 ? string.Join(" ; ", meetings) : "None")} | " +
                        $"Recent events: {(events.Length > 0 ? string.Join(" ; ", events) : "None")}";

                    string prov = ProviderMode.Value;
                    string cli = ClaudeCliPath.Value;
                    string agy = AgyCliPath.Value;
                    string codex = CodexCliPath.Value;
                    string ep = EndpointUrl.Value;
                    string fmt = ApiFormat.Value;
                    string key = ApiKey.Value;
                    string mod = ModelName.Value;

                    _ = Task.Run(async () =>
                    {
                        string lesson = await Llm.ReflectOnMatchAsync(prov, cli, agy, codex, ep, fmt, key, mod, summary);
                        if (!string.IsNullOrWhiteSpace(lesson))
                        {
                            if (lesson.Length > 220) lesson = lesson.Substring(0, 220);
                            MatchLearningStore.AddLesson(new MatchLessonEntry
                            {
                                Timestamp = DateTime.Now.ToString("MM-dd HH:mm"),
                                Role = roleName,
                                Map = mapName,
                                Result = resultStr,
                                Reason = reason,
                                Impostors = impsStr,
                                Lesson = lesson
                            });
                            Logger?.LogInfo($"[MatchLearning] Learned ({resultStr} as {roleName}): {lesson}");
                        }
                    });
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[MatchLearning] OnGameEnd error: {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(ShipStatus), nameof(ShipStatus.Start))]
        public static class MatchStartPatch
        {
            public static void Postfix()
            {
                RoundMemory.ResetForNewMatch();
                Navigator.ClearMapCache();
                SkippedTaskIds.Clear();
                KnownDeadIds.Clear();
                _lastKillPos = null;
                ClearMoveGoal();
                Llm.ResetSession(); // Fresh persistent Claude session for the new match!
                LastStatusMessage = "New match started.";
                CurrentActivity = "Starting match...";
                LastFullThought = "New match started — observing surroundings...";
            }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.Start))]
        public static class MeetingStartPatch
        {
            public static void Postfix(MeetingHud __instance)
            {
                RoundMemory.OnMeetingStart(Time.time);
                RoundMemory.SnapshotDeathsForMeeting();
                RoundMemory.SessionMeetings++;

                string reporterLabel = "Unknown";
                try
                {
                    if (__instance != null && GameData.Instance != null)
                    {
                        var rep = GameData.Instance.GetPlayerById(__instance.reporterId);
                        if (rep != null)
                            reporterLabel = $"{rep.PlayerName} ({ColorHelper.GetColorName(rep.DefaultOutfit?.ColorId ?? -1)})";
                    }
                }
                catch { }
                var died = RoundMemory.GetDiedThisRoundSnapshot();
                RoundMemory.CurrentMeetingInfo = died.Length > 0
                    ? $"Reported/called by {reporterLabel} | Died this round: {string.Join(", ", died)}"
                    : $"Emergency meeting called by {reporterLabel} (no new deaths)";

                _lastKillPos = null;
                ClearMoveGoal();
                LastStatusMessage = "Meeting started.";
                CurrentActivity = "Listening in meeting...";
            }
        }

        [HarmonyPatch(typeof(MeetingHud), nameof(MeetingHud.VotingComplete))]
        public static class MeetingVotePatternPatch
        {
            public static void Postfix(Il2CppStructArray<MeetingHud.VoterState> states, NetworkedPlayerInfo exiled, bool tie)
            {
                try
                {
                    var votes = new List<string>();
                    if (states != null && GameData.Instance != null)
                    {
                        for (int i = 0; i < states.Length; i++)
                        {
                            var state = states[i];
                            var voter = GameData.Instance.GetPlayerById(state.VoterId);
                            string voterColor = ColorHelper.GetColorName(voter?.DefaultOutfit?.ColorId ?? -1);
                            string votedFor = state.SkippedVote ? "Skip" : "NoVote";
                            if (!state.SkippedVote && state.VotedForId < 250)
                            {
                                var target = GameData.Instance.GetPlayerById(state.VotedForId);
                                votedFor = ColorHelper.GetColorName(target?.DefaultOutfit?.ColorId ?? -1);
                            }
                            votes.Add($"{voterColor}->{votedFor}");
                        }
                    }
                    string exiledStr = exiled != null ? ColorHelper.GetColorName(exiled.DefaultOutfit?.ColorId ?? -1) : (tie ? "Tie" : "Nobody");
                    string summary = $"Votes: {string.Join(", ", votes)} | Exiled: {exiledStr}";
                    RoundMemory.OnMeetingEnd(summary);
                    RoundMemory.RecordEvent(summary);
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"VotingComplete log error: {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(ChatController), nameof(ChatController.AddChat))]
        public static class ChatHistoryPatch
        {
            public static void Postfix(PlayerControl sourcePlayer, string chatText)
            {
                if (sourcePlayer == null || sourcePlayer.Data == null || string.IsNullOrWhiteSpace(chatText)) return;

                RoundMemory.RecordChat(ColorHelper.GetPlayerLabel(sourcePlayer), chatText);
                if (MeetingHud.Instance != null)
                    RoundMemory.RecordMeetingSpeaker(sourcePlayer.PlayerId);

                var local = PlayerControl.LocalPlayer;
                if (local == null || sourcePlayer == local || local.Data == null) return;

                // React in lobby only if lobby chat is enabled
                if (LobbyBehaviour.Instance != null && AllowLobbyChat.Value)
                {
                    TriggerImmediateDecision("Lobby chat received");
                    return;
                }

                // Instant reaction if someone mentions our name or color in meeting
                string myName = local.Data.PlayerName ?? "";
                string myColor = ColorHelper.GetPlayerColor(local);
                if ((!string.IsNullOrEmpty(myName) && chatText.Contains(myName, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(myColor) && chatText.Contains(myColor, StringComparison.OrdinalIgnoreCase)))
                {
                    TriggerImmediateDecision($"Mentioned in chat by {ColorHelper.GetPlayerLabel(sourcePlayer)}");
                }
            }
        }

        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.MurderPlayer))]
        public static class WitnessKillPatch
        {
            public static void Postfix(PlayerControl __instance, PlayerControl target)
            {
                var local = PlayerControl.LocalPlayer;
                if (local == null || __instance == null || target == null) return;

                // Bot itself was killed -> switch cleanly into ghost mode
                if (target == local)
                {
                    string killer = ColorHelper.GetPlayerLabel(__instance);
                    string room = Navigator.GetRoomName(local.transform.position);
                    RoundMemory.RecordEvent($"I was killed by {killer} in {room}!");
                    ClearMoveGoal();
                    CurrentActivity = "Ghost — finishing tasks";
                    LastStatusMessage = $"Killed by {killer} (Ghost Mode)";
                    return;
                }

                // Bot itself killed someone -> record crime scene & immediately flee!
                if (__instance == local)
                {
                    Vector2 killPos = target.GetTruePosition();
                    _lastKillPos = killPos;
                    _lastKillTime = Time.time;
                    string killRoom = Navigator.GetRoomName(killPos);
                    RoundMemory.RecordEvent($"I killed {ColorHelper.GetPlayerLabel(target)} in {killRoom} — STAY AWAY from {killRoom}!");

                    ClearMoveGoal();
                    var fleePos = Navigator.FindFleeRoom(killPos);
                    if (fleePos.HasValue)
                    {
                        _moveTarget = fleePos.Value;
                        _pendingGoal = "flee";
                        CurrentActivity = $"Fleeing to {Navigator.GetRoomName(fleePos.Value)}";
                    }
                    return;
                }

                // Noisemaker ship-wide death alert!
                if (target.Data?.Role?.Role == AmongUs.GameOptions.RoleTypes.Noisemaker)
                {
                    string nRoom = Navigator.GetRoomName(target.GetTruePosition());
                    string alertEvt = $"[Noisemaker Alert] {ColorHelper.GetPlayerLabel(target)} was just killed in {nRoom}!";
                    RoundMemory.RecordEvent(alertEvt);
                    Logger.LogInfo(alertEvt);
                    TriggerImmediateDecision("Noisemaker alert!");
                }

                // True line-of-sight witness check (never through walls!)
                Vector2 localPos = local.GetTruePosition();
                Vector2 targetPos = target.GetTruePosition();
                if (Vector2.Distance(localPos, targetPos) < 6.5f && Navigator.HasLineOfSight(localPos, targetPos))
                {
                    string room = Navigator.GetRoomName(targetPos);
                    string evt = $"WITNESSED KILL: {ColorHelper.GetPlayerLabel(__instance)} killed {ColorHelper.GetPlayerLabel(target)} in {room}!";
                    RoundMemory.RecordEvent(evt);
                    Logger.LogInfo($"[Witness] {evt}");
                    TriggerImmediateDecision("Witnessed a kill in LOS!");
                }
            }
        }

        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.SetScanner))]
        public static class HardClearScanPatch
        {
            public static void Postfix(PlayerControl __instance, bool on)
            {
                try
                {
                    if (!on || __instance == null) return;
                    var local = PlayerControl.LocalPlayer;
                    if (local == null || __instance == local) return;
                    bool visualsOn = GameOptionsManager.Instance?.CurrentGameOptions?.GetBool(AmongUs.GameOptions.BoolOptionNames.VisualTasks) ?? false;
                    if (!visualsOn) return;

                    Vector2 lPos = local.GetTruePosition();
                    Vector2 pPos = __instance.GetTruePosition();
                    if (Vector2.Distance(lPos, pPos) < 7.0f && Navigator.HasLineOfSight(lPos, pPos))
                    {
                        RoundMemory.RecordHardClear(ColorHelper.GetPlayerLabel(__instance), "MedBay Scan");
                    }
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(PlayerControl), nameof(PlayerControl.PlayAnimation))]
        public static class HardClearVisualAnimPatch
        {
            public static void Postfix(PlayerControl __instance, byte animType)
            {
                try
                {
                    if (__instance == null) return;
                    string visualName = animType switch
                    {
                        1 => "Shields",
                        6 => "Asteroids",
                        10 => "Trash",
                        _ => null
                    };
                    if (visualName == null) return;

                    var local = PlayerControl.LocalPlayer;
                    if (local == null || __instance == local) return;
                    bool visualsOn = GameOptionsManager.Instance?.CurrentGameOptions?.GetBool(AmongUs.GameOptions.BoolOptionNames.VisualTasks) ?? false;
                    if (!visualsOn) return;

                    Vector2 lPos = local.GetTruePosition();
                    Vector2 pPos = __instance.GetTruePosition();
                    if (Vector2.Distance(lPos, pPos) < 7.5f && Navigator.HasLineOfSight(lPos, pPos))
                    {
                        RoundMemory.RecordHardClear(ColorHelper.GetPlayerLabel(__instance), visualName);
                    }
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.CoEnterVent))]
        public static class WitnessVentPatch
        {
            public static void Postfix(PlayerPhysics __instance)
            {
                var local = PlayerControl.LocalPlayer;
                var actor = __instance?.myPlayer;
                if (local == null || actor == null || actor == local) return;

                Vector2 localPos = local.transform.position;
                Vector2 actorPos = actor.transform.position;
                if (Vector2.Distance(localPos, actorPos) < 6.0f && Navigator.HasLineOfSight(localPos, actorPos))
                {
                    string room = Navigator.GetRoomName(actorPos);
                    string evt = $"SAW VENT: {ColorHelper.GetPlayerLabel(actor)} vented in {room}!";
                    RoundMemory.RecordEvent(evt);
                    Logger.LogInfo($"[Witness] {evt}");
                    TriggerImmediateDecision("Witnessed a vent in LOS!");
                }
            }
        }

        // --- Movement Injection (runs right after PlayerPhysics.FixedUpdate) ---

        [HarmonyPatch(typeof(PlayerPhysics), nameof(PlayerPhysics.FixedUpdate))]
        public static class MovementInjectPatch
        {
            public static void Postfix(PlayerPhysics __instance)
            {
                if (!BotEnabled.Value || !AllowMove.Value) return;
                if (__instance == null || __instance.myPlayer != PlayerControl.LocalPlayer) return;
                if (MeetingHud.Instance != null || !__instance.myPlayer.CanMove) return;

                bool manualInput = Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.A) ||
                                   Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.D) ||
                                   Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.DownArrow) ||
                                   Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.RightArrow);

                if (!manualInput && Navigator.HasActiveVelocity)
                {
                    __instance.SetNormalizedVelocity(Navigator.CurrentMoveDir);
                }
            }
        }

        // --- Main Loop ---

        [HarmonyPatch(typeof(HudManager), nameof(HudManager.Update))]
        public static class HudUpdatePatch
        {
            public static void Postfix()
            {
                try
                {
                    UpdateLoop();
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"HudUpdate error: {ex.Message}");
                }
            }
        }

        private static void UpdateLoop()
        {
                var local = PlayerControl.LocalPlayer;
                if (!BotEnabled.Value || local == null)
                    return;

                bool inLobby = LobbyBehaviour.Instance != null;
                bool inMeeting = MeetingHud.Instance != null;
                bool isDead = local.Data?.IsDead ?? false;
                bool isImpostor = local.Data?.Role?.IsImpostor ?? false;

                // 1. Pre-game Lobby: wander naturally (must run BEFORE early return so lobby movement actually works!)
                if (inLobby)
                {
                    UpdateLobbyWander(local);
                    if (AllowMove.Value)
                        UpdateMovementAndGoals(local);
                    if (!AllowLobbyChat.Value) return;
                }

                // 2. Sightings tracker (line-of-sight only) + Admin/Security intel + Scientist Vitals
                if (!inLobby && !inMeeting)
                {
                    UpdateSightings(local);
                    UpdateAdminOrCamsIntel(local);
                    UpdateScientistVitals(local);
                }

                // 3. Movement & console task completion
                if (!inLobby && AllowMove.Value && !inMeeting)
                    UpdateMovementAndGoals(local);

                // 4. Instant autonomous reflexes (throttled to every 0.4s so FindObjectsOfType never lags FPS!)
                if (!inLobby && !inMeeting && !isDead)
                {
                    _reflexTimer += Time.deltaTime;
                    if (_reflexTimer >= 0.4f)
                    {
                        _reflexTimer = 0f;
                        if (AllowReport.Value && !isImpostor && TryInstantBodyReport(local))
                            return;

                        if (AllowMove.Value && !isImpostor && _pendingGoal != "sabotage" && HasActiveSabotage(local))
                            WalkToActiveSabotage(local);
                    }
                }

                // 5. Never stand around frozen outside meetings — auto-pick a task if idle > 2.5s
                if (!inLobby && !inMeeting && AllowMove.Value && !_moveTarget.HasValue && _consoleStandTimer <= 0f)
                {
                    _idleAutoTimer += Time.deltaTime;
                    if (_idleAutoTimer > 2.5f)
                    {
                        _idleAutoTimer = 0f;
                        MoveToNearestTask(local);
                    }
                }
                else
                {
                    _idleAutoTimer = 0f;
                }

                // 6. Ghosts stay completely quiet in meetings
                if (inMeeting && isDead)
                {
                    CurrentActivity = "Ghost (silent in meeting)";
                    return;
                }

                // 7. Meeting vote-timer failsafe: auto-skip if < 8s left in voting so we never stall the timer!
                if (inMeeting && !isDead && AllowVote.Value && !RoundMemory.HasVotedThisMeeting &&
                    MeetingHud.Instance.state.ToString() == "NotVoted")
                {
                    var opts = GameOptionsManager.Instance?.CurrentGameOptions;
                    if (opts != null)
                    {
                        float totalVoteWindow = opts.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime)
                                              + opts.GetInt(AmongUs.GameOptions.Int32OptionNames.VotingTime);
                        if (totalVoteWindow > 15f && (totalVoteWindow - MeetingHud.Instance.discussionTimer) <= 8.0f)
                        {
                            CastVote(local, "skip");
                            LastStatusMessage = "Auto-skipped (timer < 8s)";
                        }
                    }
                }

                // 8. Natural meeting start pause (wait 2.5s so players talk first)
                if (inMeeting && (Time.time - RoundMemory.MeetingStartTime) < 2.5f)
                    return;

                if (_requestInFlight)
                    return;

                // Smart cadence: fast in meetings (3s), relaxed mid-walk (7s), instant when idle/arrived
                float effectiveInterval = inLobby ? 12.0f
                    : inMeeting ? 3.5f
                    : (_moveTarget.HasValue && (_pendingGoal == "task" || _pendingGoal == "sabotage" || _pendingGoal == "flee"))
                        ? MathF.Max(DecisionInterval.Value, 7.0f)
                        : DecisionInterval.Value;

                _timer += Time.deltaTime;
                if (_timer < effectiveInterval)
                    return;

                _timer = 0f;
                _requestInFlight = true;
                var stateJson = GameStateCollector.CaptureState(CurrentActivity);
                // Capture all config values on main thread before entering Task.Run
                string mode = ProviderMode.Value;
                string cliPath = ClaudeCliPath.Value;
                string agyPath = AgyCliPath.Value;
                string codexPath = CodexCliPath.Value;
                // Hybrid Brain: use a sharper model inside meetings!
                string model = ModelName.Value;
                if (inMeeting && HybridMeetingSonnet.Value)
                {
                    if (mode.Equals("ClaudeCli", StringComparison.OrdinalIgnoreCase) && model.Equals("haiku", StringComparison.OrdinalIgnoreCase))
                        model = "sonnet";
                    else if (mode.Equals("AgyCli", StringComparison.OrdinalIgnoreCase) && model.Equals("gemini-3.8-flash-low", StringComparison.OrdinalIgnoreCase))
                        model = "gemini-4-neon-low";
                }
                string endpoint = EndpointUrl.Value;
                string apiFormat = ApiFormat.Value;
                string apiKey = ApiKey.Value;
                string personality = Personality.Value;

                Task.Run(async () =>
                {
                    try
                    {
                        LlmDecision decision = mode.Equals("AgyCli", StringComparison.OrdinalIgnoreCase)
                            ? await Llm.GetDecisionViaAgyCliAsync(agyPath, model, personality, stateJson)
                            : mode.Equals("ClaudeCli", StringComparison.OrdinalIgnoreCase)
                                ? await Llm.GetDecisionViaClaudeCliAsync(cliPath, model, personality, stateJson)
                                : mode.Equals("CodexCli", StringComparison.OrdinalIgnoreCase)
                                    ? await Llm.GetDecisionViaCodexCliAsync(codexPath, model, personality, stateJson)
                                    : await Llm.GetDecisionViaHttpAsync(endpoint, model, apiFormat, apiKey, personality, stateJson);

                        MainThreadQueue.Enqueue(() => ApplyDecision(decision));
                    }
                    catch (Exception ex)
                    {
                        LastStatusMessage = $"Error: {ex.Message}";
                        Logger.LogWarning($"LLM error ({mode}): {ex.Message}");
                    }
                    finally
                    {
                        _requestInFlight = false;
                    }
                });
        }

        private static void UpdateLobbyWander(PlayerControl local)
        {
            if (!AllowMove.Value) return;
            _lobbyWanderTimer -= Time.deltaTime;
            if (_lobbyWanderTimer <= 0f && !_moveTarget.HasValue)
            {
                _lobbyWanderTimer = 3.0f + (float)(Rng.NextDouble() * 3.5);
                Vector2 cur = local.transform.position;
                float rx = (float)(Rng.NextDouble() * 3.2 - 1.6);
                float ry = (float)(Rng.NextDouble() * 2.4 - 1.2);
                _moveTarget = new Vector2(Mathf.Clamp(cur.x + rx, -3.5f, 3.5f), Mathf.Clamp(cur.y + ry, -2.5f, 2.0f));
                _pendingGoal = "lobby";
                CurrentActivity = "Wandering in lobby";
            }
        }

        private static bool TryInstantBodyReport(PlayerControl local)
        {
            var bodies = UnityEngine.Object.FindObjectsOfType<DeadBody>();
            if (bodies == null) return false;
            Vector2 selfPos = local.transform.position;
            foreach (var b in bodies)
            {
                if (b == null) continue;
                float d = Vector2.Distance(selfPos, b.transform.position);
                if (d < 3.4f && Navigator.HasLineOfSight(selfPos, b.transform.position))
                {
                    ReportNearestBody(local);
                    return true;
                }
            }
            return false;
        }

        private static bool HasActiveSabotage(PlayerControl local)
        {
            if (local.myTasks == null) return false;
            foreach (var task in local.myTasks)
            {
                if (task != null && !task.IsComplete && GameStateCollector.IsSabotageTask(task.TaskType))
                    return true;
            }
            return false;
        }

        private static void UpdateSightings(PlayerControl local)
        {
            _sightingTimer += Time.deltaTime;
            if (_sightingTimer < 0.5f) return;
            _sightingTimer = 0f;

            Vector2 selfPos = local.GetTruePosition();
            // Always keep our own room & trail fresh to the exact second (frozen when a meeting starts!)
            RoundMemory.RecordMyPosition(Navigator.GetDetailedLocation(selfPos), Navigator.GetMapSide(selfPos));

            var visibleNow = new List<(PlayerControl Player, Vector2 Pos, string Label)>();
            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p == local || p.Data == null || p.Data.IsDead) continue;
                Vector2 pPos = p.GetTruePosition();
                if (Vector2.Distance(selfPos, pPos) < 8.5f && Navigator.HasLineOfSight(selfPos, pPos))
                {
                    visibleNow.Add((p, pPos, ColorHelper.GetPlayerLabel(p)));
                }
            }

            foreach (var item in visibleNow)
            {
                string loc = Navigator.GetDetailedLocation(item.Pos);
                string side = Navigator.GetMapSide(item.Pos);
                Vector2 vel = item.Player.MyPhysics != null ? item.Player.MyPhysics.Velocity : Vector2.zero;
                string heading = Navigator.GetHeadingSummary(item.Pos, vel);

                var nearOthers = new List<string>();
                foreach (var other in visibleNow)
                {
                    if (other.Player == item.Player) continue;
                    if (Vector2.Distance(item.Pos, other.Pos) <= 4.5f)
                        nearOthers.Add(ColorHelper.GetPlayerColor(other.Player));
                }
                string companions = nearOthers.Count > 0 ? string.Join(", ", nearOthers) : "";

                RoundMemory.RecordPlayerRoom(item.Label, loc, side, Time.time, heading, companions);
                string withPart = !string.IsNullOrEmpty(companions) ? $" with {companions}" : "";
                RoundMemory.RecordEvent($"Saw {item.Label} in {loc} ({heading}{withPart})");
            }
        }

        private static void UpdateAdminOrCamsIntel(PlayerControl local)
        {
            _adminIntelTimer += Time.deltaTime;
            if (_adminIntelTimer < 6.0f) return;
            _adminIntelTimer = 0f;

            string myRoom = Navigator.GetRoomName(local.GetTruePosition());
            if (!myRoom.Equals("Admin", StringComparison.OrdinalIgnoreCase) &&
                !myRoom.Equals("Security", StringComparison.OrdinalIgnoreCase))
                return;

            var counts = new Dictionary<string, int>();
            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null || p.Data.IsDead) continue;
                string r = Navigator.GetRoomName(p.GetTruePosition());
                if (r == "Hallway") continue;
                counts[r] = counts.TryGetValue(r, out int c) ? c + 1 : 1;
            }

            if (counts.Count > 0)
            {
                var summary = new List<string>();
                foreach (var kv in counts) summary.Add($"{kv.Value} in {kv.Key}");
                RoundMemory.RecordEvent($"[{myRoom} Intel] {string.Join(", ", summary)}");
            }
        }

        private static void UpdateScientistVitals(PlayerControl local)
        {
            if (local?.Data?.Role == null || local.Data.IsDead) return;
            if (local.Data.Role.Role != AmongUs.GameOptions.RoleTypes.Scientist) return;

            _vitalsTimer += Time.deltaTime;
            if (_vitalsTimer < 5.0f) return;
            _vitalsTimer = 0f;

            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null) continue;
                if (p.Data.IsDead && KnownDeadIds.Add(p.PlayerId))
                {
                    string evt = $"[Vitals] {ColorHelper.GetPlayerLabel(p)} JUST DIED!";
                    RoundMemory.RecordEvent(evt);
                    Logger.LogInfo(evt);
                }
            }
        }

        private static void UpdateMovementAndGoals(PlayerControl local)
        {
            // Natural pause while standing at a task console (doing or faking the minigame!)
            if (_consoleStandTimer > 0f)
            {
                _consoleStandTimer -= Time.deltaTime;
                Navigator.ResetStuck();
                if (_consoleStandTimer <= 0f)
                {
                    if (_isScanning)
                    {
                        try { local.RpcSetScanner(false); } catch { }
                        _isScanning = false;
                    }
                    if (!_pendingFakeTask && _pendingCompleteTask != null && !_pendingCompleteTask.IsComplete)
                    {
                        // Verify we are actually physically standing next to the task console!
                        bool nearConsole = true;
                        if (_pendingCompleteTask.HasLocation && _pendingCompleteTask.Locations != null && _pendingCompleteTask.Locations.Count > 0)
                        {
                            nearConsole = Vector2.Distance(local.GetTruePosition(), _pendingCompleteTask.Locations[0]) <= 2.4f;
                        }

                        if (nearConsole)
                        {
                            var normalTask = _pendingCompleteTask.TryCast<NormalPlayerTask>();
                            bool isMultiRoomTask = normalTask != null && (
                                normalTask.TaskType == TaskTypes.FixWiring ||
                                normalTask.TaskType == TaskTypes.UploadData ||
                                normalTask.TaskType == TaskTypes.DivertPower ||
                                normalTask.TaskType == TaskTypes.EmptyGarbage ||
                                normalTask.TaskType == TaskTypes.FuelEngines ||
                                normalTask.TaskType == TaskTypes.AlignEngineOutput);

                            if (isMultiRoomTask && normalTask.TaskStep + 1 < normalTask.MaxStep)
                            {
                                normalTask.NextStep();
                                LastStatusMessage = $"Task step {normalTask.TaskStep}/{normalTask.MaxStep}: {normalTask.TaskType}";
                                Logger.LogInfo($"[Bot Task] Advanced step {normalTask.TaskStep}/{normalTask.MaxStep} on {normalTask.TaskType}");
                            }
                            else
                            {
                                local.RpcCompleteTask(_pendingCompleteTask.Id);
                                RoundMemory.SessionTasksCompleted++;
                                LastStatusMessage = $"Completed: {_pendingCompleteTask.TaskType}";
                                Logger.LogInfo($"[Bot Task] Completed {_pendingCompleteTask.TaskType}");
                            }
                        }
                    }
                    else if (_pendingFakeTask)
                    {
                        LastStatusMessage = "Finished faking task.";
                    }
                    _pendingCompleteTask = null;
                    _pendingFakeTask = false;
                    CurrentActivity = "Choosing next move...";
                    _timer = DecisionInterval.Value;
                }
                return;
            }

            // Stealth tail: follow suspect from ~4.4-5.2 units behind (near edge of their vision, not hugging them!)
            if (_pendingGoal == "tail")
            {
                if (_tailTarget == null || _tailTarget.Data == null || _tailTarget.Data.IsDead)
                {
                    ClearMoveGoal();
                    return;
                }
                Vector2 tPos = _tailTarget.GetTruePosition();
                float dist = Vector2.Distance(local.GetTruePosition(), tPos);
                if (dist <= 4.3f)
                {
                    // Close enough to keep tabs without crowding them — pause discreetly
                    Navigator.ResetStuck();
                    return;
                }
                _moveTarget = tPos;
            }

            // Fake-leave & re-enter room check: wait 2.8s outside, then loop back in!
            if (_pendingGoal == "recheck_wait" && _recheckRoomPos.HasValue)
            {
                _recheckWaitTimer -= Time.deltaTime;
                if (_recheckWaitTimer <= 0f)
                {
                    _moveTarget = _recheckRoomPos.Value;
                    _pendingGoal = "recheck_enter";
                    CurrentActivity = $"Re-entering {_recheckRoomName} to check!";
                    LastStatusMessage = CurrentActivity;
                }
                return;
            }

            // Track moving kill target dynamically
            if (_pendingGoal == "kill" && _killTarget != null && !_killTarget.Data.IsDead)
            {
                _moveTarget = _killTarget.GetTruePosition();
            }

            if (!_moveTarget.HasValue || !local.CanMove)
                return;

            // If pathfinder failed twice to reach this task, skip it and move to another task!
            if (Navigator.IsUnreachable && _pendingGoal == "task" && _activeTaskTarget != null)
            {
                SkippedTaskIds.Add(_activeTaskTarget.Id);
                Logger.LogInfo($"[Bot Nav] Skipping unreachable task {_activeTaskTarget.TaskType}");
                ClearMoveGoal();
                MoveToNearestTask(local);
                return;
            }

            float stopDist = _pendingGoal switch
            {
                "task" => 0.85f,
                "sabotage" => 0.85f,
                "kill" => 1.35f,
                "emergency" => 1.4f,
                _ => 0.7f
            };

            bool arrived = Navigator.MoveToward(local, _moveTarget.Value, stopDist);
            if (!arrived) return;

            string goal = _pendingGoal;
            var taskTarget = _activeTaskTarget;
            var killTarget = _killTarget;
            var savedRecheckPos = _recheckRoomPos;
            string savedRecheckName = _recheckRoomName;
            ClearMoveGoal();

            if (goal == "task" && taskTarget != null && !taskTarget.IsComplete)
            {
                bool isImpostor = local.Data?.Role?.IsImpostor ?? false;
                _pendingCompleteTask = taskTarget;
                _pendingFakeTask = isImpostor;
                // Play real visual task animations so watching Crewmates can hard-clear the bot!
                if (!isImpostor && taskTarget.TaskType == TaskTypes.SubmitScan)
                {
                    try { local.RpcSetScanner(true); _isScanning = true; } catch { }
                    _consoleStandTimer = 6.5f;
                }
                else if (!isImpostor && taskTarget.TaskType == TaskTypes.ClearAsteroids)
                {
                    try { local.RpcPlayAnimation(6); } catch { } // Weapons cannon animation
                    _consoleStandTimer = 4.5f;
                }
                else if (!isImpostor && taskTarget.TaskType == TaskTypes.PrimeShields)
                {
                    try { local.RpcPlayAnimation(1); } catch { } // Shields lights animation
                    _consoleStandTimer = 3.5f;
                }
                else if (!isImpostor && taskTarget.TaskType == TaskTypes.EmptyGarbage)
                {
                    var nt = taskTarget.TryCast<NormalPlayerTask>();
                    // Trash chute visual plays on final step (Storage)
                    if (nt == null || nt.TaskStep + 1 >= nt.MaxStep)
                    {
                        try { local.RpcPlayAnimation(10); } catch { } // Trash chute ejection animation
                    }
                    _consoleStandTimer = 3.8f;
                }
                else
                {
                    // Realistic 3.5–6.0s console time so it looks completely legit like a real player doing the minigame
                    _consoleStandTimer = (float)(3.5 + Rng.NextDouble() * 2.5);
                }
                CurrentActivity = isImpostor
                    ? $"Faking {taskTarget.TaskType}..."
                    : $"Doing {taskTarget.TaskType}...";
                LastStatusMessage = CurrentActivity;
            }
            else if (goal == "sabotage")
            {
                // Only fix sabotage if physically standing right at the sabotage console (<= 2.2 units)
                if (HasActiveSabotage(local))
                {
                    FixActiveSabotage(local);
                    CurrentActivity = "Sabotage fixed!";
                    _timer = DecisionInterval.Value;
                }
            }
            else if (goal == "emergency")
            {
                if (local.RemainingEmergencies > 0 && ShipStatus.Instance != null && ShipStatus.Instance.EmergencyCooldown <= 0f && !HasActiveSabotage(local))
                {
                    local.CmdReportDeadBody(null);
                    LastStatusMessage = "Called Emergency Meeting!";
                    CurrentActivity = "Emergency meeting!";
                }
                else
                {
                    CurrentActivity = "Emergency on cooldown";
                }
            }
            else if (goal == "kill" && killTarget != null && AllowImpostorActions.Value)
            {
                if (MeetingHud.Instance == null && !killTarget.Data.IsDead && local.killTimer <= 0.1f &&
                    Vector2.Distance(local.GetTruePosition(), killTarget.GetTruePosition()) <= 1.85f)
                {
                    local.CmdCheckMurder(killTarget);
                    RoundMemory.SessionKills++;
                    LastStatusMessage = $"Killed {ColorHelper.GetPlayerLabel(killTarget)}";
                    Logger.LogInfo($"[Bot Kill] Killed {ColorHelper.GetPlayerLabel(killTarget)}");
                }
            }
            else if (goal == "flee")
            {
                CurrentActivity = "Safe in new room";
                _timer = DecisionInterval.Value;
            }
            else if (goal == "recheck_leave" && savedRecheckPos.HasValue)
            {
                // Reached hallway outside room — wait 2.8s then loop right back in!
                _recheckRoomPos = savedRecheckPos;
                _recheckRoomName = savedRecheckName;
                _pendingGoal = "recheck_wait";
                _recheckWaitTimer = 2.8f;
                CurrentActivity = $"Waiting outside {_recheckRoomName}...";
            }
            else if (goal == "recheck_enter")
            {
                CurrentActivity = $"Checked {savedRecheckName}!";
                _timer = DecisionInterval.Value;
            }
            else
            {
                CurrentActivity = "Arrived";
            }
        }

        private static void ApplyDecision(LlmDecision decision)
        {
            var local = PlayerControl.LocalPlayer;
            if (decision == null || local == null) return;

            if (!string.IsNullOrWhiteSpace(decision.Thought))
            {
                LastFullThought = decision.Thought.Trim();
                RoundMemory.RecordThought(LastFullThought);
                Logger.LogInfo($"[Bot Thought] {LastFullThought}");
            }

            if (decision.SuspectNotes != null && decision.SuspectNotes.Count > 0)
            {
                RoundMemory.UpdateSuspectBoard(decision.SuspectNotes);
            }

            bool isDead = local.Data?.IsDead ?? false;
            bool isImpostor = local.Data?.Role?.IsImpostor ?? false;
            var action = (decision.Action ?? "idle").ToLowerInvariant();

            switch (action)
            {
                case "chat":
                    if (AllowChat.Value && !isDead && !string.IsNullOrWhiteSpace(decision.Message))
                    {
                        // Only chat in meetings or lobby; light 3.5s anti-rate-limit cooldown, no per-meeting message cap!
                        bool canChatNow = MeetingHud.Instance != null || (LobbyBehaviour.Instance != null && AllowLobbyChat.Value);
                        if (!canChatNow) return;

                        if (Time.time - RoundMemory.LastChatTime < 3.5f)
                            return;

                        string cleanMsg = decision.Message.Replace("\r", " ").Replace("\n", " ").Trim();
                        if (cleanMsg.Length > 115) cleanMsg = cleanMsg.Substring(0, 115);
                        if (string.IsNullOrWhiteSpace(cleanMsg)) return;

                        RoundMemory.LastChatTime = Time.time;
                        local.RpcSendChat(cleanMsg);
                        LastStatusMessage = $"Chat: {cleanMsg}";
                        CurrentActivity = "Chatting";
                        Logger.LogInfo($"[Bot Chat] {cleanMsg}");
                    }
                    break;

                case "vote":
                    if (AllowVote.Value && !isDead && MeetingHud.Instance != null && !RoundMemory.HasVotedThisMeeting &&
                        MeetingHud.Instance.state.ToString() == "NotVoted")
                    {
                        // Hard guard: don't insta-vote! Wait until >= 20s into voting OR >= half of living players voted
                        int discTime = GameOptionsManager.Instance?.CurrentGameOptions?.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime) ?? 0;
                        float votingElapsed = MeetingHud.Instance.discussionTimer - discTime;
                        int votedCount = 0, aliveTotal = 0;
                        if (MeetingHud.Instance.playerStates != null)
                        {
                            foreach (var ps in MeetingHud.Instance.playerStates)
                            {
                                if (ps == null || ps.AmDead) continue;
                                aliveTotal++;
                                if (ps.DidVote) votedCount++;
                            }
                        }
                        bool enoughVotes = aliveTotal > 0 && votedCount >= Math.Max(2, aliveTotal / 2);
                        if (votingElapsed < 20f && !enoughVotes)
                        {
                            CurrentActivity = $"Listening before voting ({votingElapsed:F0}s)...";
                            return;
                        }
                        CastVote(local, decision.TargetPlayer);
                    }
                    break;

                case "report":
                    if (AllowReport.Value && !isDead && MeetingHud.Instance == null)
                        ReportNearestBody(local);
                    break;

                case "emergency":
                    if (AllowMove.Value && !isDead && MeetingHud.Instance == null)
                        WalkToEmergencyButton(local);
                    break;

                case "fix_sabotage":
                    if (AllowMove.Value && !isDead && MeetingHud.Instance == null)
                        WalkToActiveSabotage(local);
                    break;

                case "task":
                    if (AllowMove.Value && MeetingHud.Instance == null && _consoleStandTimer <= 0f && _pendingGoal != "flee")
                        MoveToNearestTask(local);
                    break;

                case "move":
                    if (AllowMove.Value && MeetingHud.Instance == null && _consoleStandTimer <= 0f && _pendingGoal != "flee")
                        SetMoveTarget(decision);
                    break;

                case "tail":
                    if (AllowMove.Value && MeetingHud.Instance == null && _consoleStandTimer <= 0f && _pendingGoal != "flee")
                        StartStealthTail(decision.TargetPlayer);
                    break;

                case "recheck":
                    if (AllowMove.Value && MeetingHud.Instance == null && _consoleStandTimer <= 0f && _pendingGoal != "flee")
                        StartRoomRecheck(local, decision.Room);
                    break;

                case "kill":
                    if (AllowImpostorActions.Value && isImpostor && !isDead && MeetingHud.Instance == null)
                        StartKillTarget(local, decision.TargetPlayer);
                    break;

                case "vent":
                    // Strict role check so Crewmates NEVER send an invalid vent RPC (prevents server kick)
                    bool canVent = isImpostor || (local.Data?.Role?.Role == AmongUs.GameOptions.RoleTypes.Engineer);
                    if (AllowImpostorActions.Value && canVent && !isDead && MeetingHud.Instance == null)
                        UseNearestVent(local);
                    break;

                case "sabotage":
                    if (AllowImpostorActions.Value && isImpostor && MeetingHud.Instance == null)
                        TriggerSabotage(decision.SabotageType);
                    break;

                case "ability":
                    if (MeetingHud.Instance == null || local.Data?.Role?.Role == AmongUs.GameOptions.RoleTypes.Judge)
                        UseSpecialRoleAbility(local, decision.TargetPlayer, decision.Message);
                    break;

                default:
                    if (MeetingHud.Instance != null)
                        CurrentActivity = RoundMemory.HasVotedThisMeeting ? "Waiting for votes..." : "Listening...";
                    break;
            }
        }

        private static void CastVote(PlayerControl local, string targetQuery)
        {
            byte targetId = 253;
            string label = "Skip";

            if (!string.IsNullOrWhiteSpace(targetQuery) &&
                !targetQuery.Equals("skip", StringComparison.OrdinalIgnoreCase))
            {
                var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
                if (target != null && !target.Data.IsDead)
                {
                    targetId = target.PlayerId;
                    label = ColorHelper.GetPlayerLabel(target);
                }
            }

            MeetingHud.Instance.CmdCastVote(local.PlayerId, targetId);
            RoundMemory.HasVotedThisMeeting = true;
            LastStatusMessage = $"Voted: {label}";
            CurrentActivity = $"Voted {label}";
            Logger.LogInfo($"[Bot Vote] Voted for: {label}");
        }

        private static void ReportNearestBody(PlayerControl local)
        {
            var bodies = UnityEngine.Object.FindObjectsOfType<DeadBody>();
            if (bodies == null) return;

            DeadBody closest = null;
            float bestDist = 3.0f;
            Vector2 selfPos = local.GetTruePosition();

            foreach (var b in bodies)
            {
                if (b == null) continue;
                Vector2 bPos = b.transform.position;
                float d = Vector2.Distance(selfPos, bPos);
                if (d < bestDist && Navigator.HasLineOfSight(selfPos, bPos))
                {
                    bestDist = d;
                    closest = b;
                }
            }

            if (closest != null)
            {
                string bodyRoom = Navigator.GetRoomName(closest.transform.position);
                var victimData = GameData.Instance?.GetPlayerById(closest.ParentId);
                string victimName = victimData?.PlayerName ?? "body";

                // Last-seen-leaving deduction!
                var recentSuspects = RoundMemory.GetRecentPlayersInRoom(bodyRoom, Time.time, 18f);
                if (recentSuspects.Count > 0)
                {
                    RoundMemory.RecordEvent($"HIGH SUS: Recently in {bodyRoom} before {victimName}'s body: {string.Join(", ", recentSuspects)}");
                }

                local.CmdReportDeadBody(victimData);
                RoundMemory.SessionReports++;
                LastStatusMessage = $"Reported {victimName} in {bodyRoom}!";
                CurrentActivity = "Reporting body!";
                Logger.LogInfo($"[Bot Report] Reported body ID {closest.ParentId} in {bodyRoom}");
            }
        }

        private static void WalkToEmergencyButton(PlayerControl local)
        {
            if (ShipStatus.Instance == null) return;
            var cafe = Navigator.FindRoomCenter("Cafeteria");
            if (cafe.HasValue)
            {
                _moveTarget = cafe.Value;
                _pendingGoal = "emergency";
                CurrentActivity = "Running to Emergency Button";
                LastStatusMessage = CurrentActivity;
            }
        }

        private static void WalkToActiveSabotage(PlayerControl local)
        {
            if (local.myTasks == null) return;
            Vector2 selfPos = local.GetTruePosition();
            Vector2? bestTarget = null;
            string bestRoom = "Unknown";
            float bestDist = float.MaxValue;

            foreach (var task in local.myTasks)
            {
                if (task == null || task.IsComplete || !GameStateCollector.IsSabotageTask(task.TaskType)) continue;
                if (Navigator.TryFindTaskConsole(task, selfPos, out Vector2 pos, out string roomName, out _))
                {
                    float d = Vector2.Distance(selfPos, pos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestTarget = pos;
                        bestRoom = roomName;
                    }
                }
            }

            if (bestTarget.HasValue)
            {
                _moveTarget = bestTarget.Value;
                _pendingGoal = "sabotage";
                CurrentActivity = $"Fixing sabotage @ {bestRoom}";
                LastStatusMessage = CurrentActivity;
            }
        }

        private static void FixActiveSabotage(PlayerControl local)
        {
            if (ShipStatus.Instance == null || local.myTasks == null) return;
            Vector2 feetPos = local.GetTruePosition();

            // Must be physically standing next to a real console (<= 2.2 units) — never fix remotely!
            Console nearestConsole = null;
            if (ShipStatus.Instance.AllConsoles != null)
            {
                float bestDist = 2.2f;
                foreach (var c in ShipStatus.Instance.AllConsoles)
                {
                    if (c == null) continue;
                    float d = Vector2.Distance(feetPos, c.transform.position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        nearestConsole = c;
                    }
                }
            }
            if (nearestConsole == null) return;
            byte nearestConsoleId = (byte)nearestConsole.ConsoleId;

            foreach (var task in local.myTasks)
            {
                if (task == null || task.IsComplete || !GameStateCollector.IsSabotageTask(task.TaskType)) continue;
                switch (task.TaskType)
                {
                    case TaskTypes.ResetReactor:
                        ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Reactor, (byte)(64 | nearestConsoleId));
                        break;
                    case TaskTypes.ResetSeismic:
                        ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Laboratory, (byte)(64 | nearestConsoleId));
                        break;
                    case TaskTypes.RestoreOxy:
                        ShipStatus.Instance.RpcUpdateSystem(SystemTypes.LifeSupp, (byte)(64 | nearestConsoleId));
                        break;
                    case TaskTypes.FixComms:
                        ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Comms, 0);
                        break;
                    case TaskTypes.FixLights:
                        if (ShipStatus.Instance.Systems.TryGetValue(SystemTypes.Electrical, out var elecObj))
                        {
                            var sw = elecObj.TryCast<SwitchSystem>();
                            if (sw != null)
                            {
                                for (byte i = 0; i < 5; i++)
                                {
                                    byte mask = (byte)(1 << i);
                                    if ((sw.ActualSwitches & mask) != (sw.ExpectedSwitches & mask))
                                    {
                                        ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Electrical, i);
                                        break;
                                    }
                                }
                            }
                        }
                        break;
                }
                LastStatusMessage = $"Repaired {task.TaskType}";
                Logger.LogInfo($"[Bot Sabotage] Repaired {task.TaskType} (console {nearestConsoleId})");
                return;
            }
        }

        private static void MoveToNearestTask(PlayerControl local)
        {
            if (local.myTasks == null) return;

            Vector2 selfPos = local.GetTruePosition();
            PlayerTask bestTask = null;
            Vector2? bestPos = null;
            string bestRoom = "Unknown";
            float bestDist = float.MaxValue;

            bool avoidKillZone = (local.Data?.Role?.IsImpostor ?? false) && _lastKillPos.HasValue && (Time.time - _lastKillTime) < 45f;

            foreach (var task in local.myTasks)
            {
                if (task == null || task.IsComplete || GameStateCollector.IsSabotageTask(task.TaskType)) continue;
                if (SkippedTaskIds.Contains(task.Id)) continue;
                if (!Navigator.TryFindTaskConsole(task, selfPos, out Vector2 tPos, out string tRoom, out _)) continue;

                if (avoidKillZone && Vector2.Distance(tPos, _lastKillPos.Value) < 11.0f) continue;
                float d = Vector2.Distance(selfPos, tPos);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestPos = tPos;
                    bestTask = task;
                    bestRoom = tRoom;
                }
            }

            // If all tasks were skipped, reset skip list and retry
            if (bestTask == null && SkippedTaskIds.Count > 0)
            {
                SkippedTaskIds.Clear();
                return;
            }

            if (bestPos.HasValue && bestTask != null)
            {
                // Don't reset path if we're already heading to this exact task
                if (_pendingGoal == "task" && _activeTaskTarget != null && _activeTaskTarget.Id == bestTask.Id)
                    return;

                _moveTarget = bestPos.Value;
                _activeTaskTarget = bestTask;
                _pendingGoal = "task";
                CurrentActivity = $"Walking -> {bestRoom} ({bestTask.TaskType})";
                LastStatusMessage = CurrentActivity;
                Logger.LogInfo($"[Bot Task] Moving to {bestTask.TaskType} in {bestRoom}");
            }
            else
            {
                // All tasks complete — patrol Security/Cafeteria/Admin
                var patrol = Navigator.FindRoomCenter("Security") ?? Navigator.FindRoomCenter("Cafeteria");
                if (patrol.HasValue)
                {
                    _moveTarget = patrol.Value;
                    _pendingGoal = "patrol";
                    CurrentActivity = "Tasks done — patrolling";
                }
            }
        }

        private static void SetMoveTarget(LlmDecision decision)
        {
            ClearMoveGoal();

            if (!string.IsNullOrWhiteSpace(decision.Room))
            {
                var roomCenter = Navigator.FindRoomCenter(decision.Room);
                if (roomCenter.HasValue)
                {
                    _moveTarget = roomCenter.Value;
                    CurrentActivity = $"Walking -> {decision.Room}";
                    LastStatusMessage = CurrentActivity;
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(decision.TargetPlayer))
            {
                var target = ColorHelper.FindPlayerByNameOrColor(decision.TargetPlayer);
                if (target != null)
                {
                    _moveTarget = target.transform.position;
                    CurrentActivity = $"Following {ColorHelper.GetPlayerLabel(target)}";
                    LastStatusMessage = CurrentActivity;
                    return;
                }
            }

            if (decision.X.HasValue && decision.Y.HasValue)
            {
                _moveTarget = new Vector2(decision.X.Value, decision.Y.Value);
                CurrentActivity = $"Walking to ({decision.X.Value:F1}, {decision.Y.Value:F1})";
                LastStatusMessage = CurrentActivity;
            }
        }

        private static void StartStealthTail(string targetQuery)
        {
            var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
            if (target == null || target == PlayerControl.LocalPlayer || target.Data == null || target.Data.IsDead)
                return;

            ClearMoveGoal();
            _tailTarget = target;
            _moveTarget = target.GetTruePosition();
            _pendingGoal = "tail";
            CurrentActivity = $"Shadowing {ColorHelper.GetPlayerLabel(target)}";
            LastStatusMessage = CurrentActivity;
        }

        private static void StartRoomRecheck(PlayerControl local, string roomName)
        {
            Vector2 selfPos = local.GetTruePosition();
            string targetRoom = !string.IsNullOrWhiteSpace(roomName) ? roomName : Navigator.GetRoomName(selfPos);
            Vector2? roomCenter = Navigator.FindRoomCenter(targetRoom);
            if (!roomCenter.HasValue) return;

            // Step ~5.5 units away from the room first (fake leaving), then loop back in!
            var awayRoom = Navigator.FindFleeRoom(roomCenter.Value);
            Vector2 stepOutPos = awayRoom.HasValue
                ? Vector2.Lerp(roomCenter.Value, awayRoom.Value, 0.45f)
                : selfPos + new Vector2(4.5f, 0f);

            ClearMoveGoal();
            _recheckRoomPos = roomCenter.Value;
            _recheckRoomName = targetRoom;
            _moveTarget = stepOutPos;
            _pendingGoal = "recheck_leave";
            CurrentActivity = $"Fake-leaving {targetRoom} to recheck";
            LastStatusMessage = CurrentActivity;
        }

        private static void StartKillTarget(PlayerControl local, string targetQuery)
        {
            if (local.killTimer > 0.1f) return;

            var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
            if (target == null || target == local || target.Data.IsDead || (target.Data.Role?.IsImpostor ?? false))
                return;

            _killTarget = target;
            _moveTarget = target.transform.position;
            _pendingGoal = "kill";
            CurrentActivity = $"Hunting {ColorHelper.GetPlayerLabel(target)}";
            LastStatusMessage = CurrentActivity;
        }

        private static void UseNearestVent(PlayerControl local)
        {
            if (ShipStatus.Instance == null || ShipStatus.Instance.AllVents == null) return;

            Vent closest = null;
            float bestDist = 1.8f;
            Vector2 selfPos = local.GetTruePosition();

            foreach (var v in ShipStatus.Instance.AllVents)
            {
                if (v == null) continue;
                float d = Vector2.Distance(selfPos, v.transform.position);
                if (d < bestDist)
                {
                    bestDist = d;
                    closest = v;
                }
            }

            if (closest != null)
            {
                if (local.inVent)
                {
                    // Hop through a connected vent (Left/Right/Center) to escape into another room before exiting!
                    var neighbors = new List<Vent>();
                    if (closest.Left != null) neighbors.Add(closest.Left);
                    if (closest.Right != null) neighbors.Add(closest.Right);
                    if (closest.Center != null) neighbors.Add(closest.Center);

                    Vent exitVent = closest;
                    if (neighbors.Count > 0)
                    {
                        // Prefer a vent farthest from our last kill location if fleeing
                        float bestScore = -1f;
                        foreach (var nv in neighbors)
                        {
                            float score = _lastKillPos.HasValue
                                ? Vector2.Distance(nv.transform.position, _lastKillPos.Value)
                                : (float)Rng.NextDouble();
                            if (score > bestScore)
                            {
                                bestScore = score;
                                exitVent = nv;
                            }
                        }
                        if (exitVent != closest && local.NetTransform != null)
                        {
                            Vector2 destPos = (Vector2)exitVent.transform.position + (Vector2)exitVent.Offset;
                            local.NetTransform.RpcSnapTo(destPos);
                        }
                    }

                    local.MyPhysics.RpcExitVent(exitVent.Id);
                    string exitRoom = Navigator.GetRoomName(exitVent.transform.position);
                    CurrentActivity = $"Vented -> {exitRoom}";
                    LastStatusMessage = $"Vent-hopped & exited in {exitRoom}";
                    Logger.LogInfo($"[Bot Vent] Hopped & exited vent {exitVent.Id} in {exitRoom}");
                }
                else
                {
                    local.MyPhysics.RpcEnterVent(closest.Id);
                    CurrentActivity = "In vent";
                    LastStatusMessage = $"Entered vent in {Navigator.GetRoomName(selfPos)}";
                    // Trigger quick next turn so he hops & exits cleanly
                    _timer = DecisionInterval.Value;
                }
            }
        }

        private static void TriggerSabotage(string sabotageType)
        {
            if (ShipStatus.Instance == null) return;
            var s = (sabotageType ?? "lights").ToLowerInvariant();

            switch (s)
            {
                case "reactor":
                    ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Sabotage, (byte)SystemTypes.Reactor);
                    LastStatusMessage = "Sabotaged Reactor";
                    break;
                case "o2":
                    ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Sabotage, (byte)SystemTypes.LifeSupp);
                    LastStatusMessage = "Sabotaged O2";
                    break;
                case "comms":
                    ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Sabotage, (byte)SystemTypes.Comms);
                    LastStatusMessage = "Sabotaged Comms";
                    break;
                case "doors":
                    var local = PlayerControl.LocalPlayer;
                    if (local != null && ShipStatus.Instance.AllRooms != null)
                    {
                        foreach (var room in ShipStatus.Instance.AllRooms)
                        {
                            if (room != null && room.roomArea != null && room.roomArea.OverlapPoint(local.transform.position))
                            {
                                ShipStatus.Instance.RpcCloseDoorsOfType(room.RoomId);
                                LastStatusMessage = $"Closed doors in {room.RoomId}";
                                return;
                            }
                        }
                    }
                    break;
                default:
                    ShipStatus.Instance.RpcUpdateSystem(SystemTypes.Sabotage, (byte)SystemTypes.Electrical);
                    LastStatusMessage = "Sabotaged Lights";
                    break;
            }
            CurrentActivity = LastStatusMessage;
        }

        internal static void SendInfluencerMessageFromWeb(string targetQuery, string hintText)
        {
            var local = PlayerControl.LocalPlayer;
            if (local?.Data?.Role == null || local.Data.Role.Role != AmongUs.GameOptions.RoleTypes.SpiritGuide)
            {
                LastStatusMessage = "Not currently Influencer (SpiritGuide) role.";
                return;
            }
            UseSpecialRoleAbility(local, targetQuery, hintText);
        }

        private static void UseSpecialRoleAbility(PlayerControl local, string targetQuery, string hintText = "")
        {
            if (local?.Data?.Role == null) return;
            if (HudManager.Instance?.AbilityButton != null && HudManager.Instance.AbilityButton.isCoolingDown)
                return;
            var roleType = local.Data.Role.Role;

            if (roleType == AmongUs.GameOptions.RoleTypes.Shapeshifter && AllowImpostorActions.Value)
            {
                var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
                if (target == null || target == local || target.Data.IsDead)
                {
                    foreach (var p in PlayerControl.AllPlayerControls)
                    {
                        if (p != null && p != local && !p.Data.IsDead && !(p.Data.Role?.IsImpostor ?? false))
                        {
                            target = p;
                            break;
                        }
                    }
                }
                if (target != null)
                {
                    local.CmdCheckShapeshift(target, true);
                    LastStatusMessage = $"Shapeshifted into {ColorHelper.GetPlayerLabel(target)}";
                    CurrentActivity = LastStatusMessage;
                }
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.GuardianAngel)
            {
                var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
                if (target == null || target == local || target.Data.IsDead)
                {
                    foreach (var p in PlayerControl.AllPlayerControls)
                    {
                        if (p != null && p != local && !p.Data.IsDead)
                        {
                            target = p;
                            break;
                        }
                    }
                }
                if (target != null)
                {
                    local.CmdCheckProtect(target);
                    LastStatusMessage = $"Protected {ColorHelper.GetPlayerLabel(target)}";
                    CurrentActivity = LastStatusMessage;
                }
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.Phantom && AllowImpostorActions.Value)
            {
                local.CmdCheckVanish(1f);
                LastStatusMessage = "Used Phantom Vanish";
                CurrentActivity = LastStatusMessage;
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.Judge && MeetingHud.Instance != null)
            {
                try
                {
                    var jr = local.Data.Role.TryCast<JudgeRole>();
                    if (jr != null && jr.HasAnOverruleUse && !jr.HasAlreadyOverruledThisMeeting && !jr.IsBlockedByTasks())
                    {
                        var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
                        if (target != null && target != local && target.Data != null && !target.Data.IsDead)
                        {
                            bool ok = jr.TryOverrule(target.PlayerId);
                            LastStatusMessage = ok
                                ? $"Judge Overruled: {ColorHelper.GetPlayerLabel(target)}"
                                : $"Judge Overrule failed on {ColorHelper.GetPlayerLabel(target)}";
                            CurrentActivity = LastStatusMessage;
                            Logger?.LogInfo($"[Judge] {LastStatusMessage}");
                        }
                    }
                }
                catch (Exception ex) { Logger?.LogWarning($"[Judge] Error: {ex.Message}"); }
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.Detective && MeetingHud.Instance == null)
            {
                try
                {
                    var dr = local.Data.Role.TryCast<DetectiveRole>();
                    if (dr != null && !dr.IsCoolingDown)
                    {
                        var target = ColorHelper.FindPlayerByNameOrColor(targetQuery) ?? dr.FindClosestTarget();
                        if (target != null && target != local && target.Data != null && !target.Data.IsDead)
                        {
                            dr.SetPlayerTarget(target);
                            dr.Interrogate();
                            LastStatusMessage = $"Detective Interrogated {ColorHelper.GetPlayerLabel(target)}";
                            CurrentActivity = LastStatusMessage;
                            RoundMemory.RecordEvent($"[Detective] Interrogated {ColorHelper.GetPlayerLabel(target)}");
                        }
                    }
                }
                catch (Exception ex) { Logger?.LogWarning($"[Detective] Error: {ex.Message}"); }
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.Tracker && MeetingHud.Instance == null)
            {
                try
                {
                    var tr = local.Data.Role.TryCast<TrackerRole>();
                    if (tr != null && !tr.IsCoolingDown && !tr.isTrackingActive)
                    {
                        var target = ColorHelper.FindPlayerByNameOrColor(targetQuery) ?? tr.FindClosestTarget();
                        if (target != null && target != local && target.Data != null && !target.Data.IsDead)
                        {
                            tr.SetPlayerTarget(target);
                            tr.UseAbility();
                            LastStatusMessage = $"Tracker tagged {ColorHelper.GetPlayerLabel(target)}";
                            CurrentActivity = LastStatusMessage;
                            RoundMemory.RecordEvent($"[Tracker] Started tracking {ColorHelper.GetPlayerLabel(target)}");
                        }
                    }
                }
                catch (Exception ex) { Logger?.LogWarning($"[Tracker] Error: {ex.Message}"); }
            }
            else if (roleType == AmongUs.GameOptions.RoleTypes.SpiritGuide)
            {
                try
                {
                    var sg = local.Data.Role.TryCast<SpiritGuideRole>();
                    if (sg == null || sg.IsCoolingDown || sg.SendingImage) return;

                    var target = ColorHelper.FindPlayerByNameOrColor(targetQuery);
                    if (target == null || target == local || target.Data == null || target.Data.IsDead)
                        target = sg.FindClosestTarget();
                    if (target == null || target == local || target.Data == null || target.Data.IsDead)
                    {
                        foreach (var p in PlayerControl.AllPlayerControls)
                        {
                            if (p != null && p != local && p.Data != null && !p.Data.IsDead && !(p.Data.Role?.IsImpostor ?? false))
                            {
                                target = p;
                                break;
                            }
                        }
                    }
                    if (target == null) return;

                    sg.SetPlayerTarget(target);
                    if (!sg.imagesGenerated)
                        sg.GenerateRandomImages();

                    var picked = new List<SpiritGuideImageButton>();
                    var pickedNames = new List<string>();
                    if (sg.imageButtons != null && sg.imageButtons.Count > 0)
                    {
                        string[] keywords = (hintText ?? "").ToLowerInvariant().Split(new[] { ' ', ',', '.', ';', ':', '/', '-' }, StringSplitOptions.RemoveEmptyEntries);
                        if (keywords.Length > 0)
                        {
                            for (int i = 0; i < sg.imageButtons.Count && picked.Count < 3; i++)
                            {
                                var btn = sg.imageButtons[i];
                                string spName = btn?.spiritGuideImage?.sprite?.name ?? "";
                                if (string.IsNullOrEmpty(spName)) continue;
                                foreach (var kw in keywords)
                                {
                                    if (kw.Length >= 2 && spName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                                    {
                                        picked.Add(btn);
                                        pickedNames.Add(spName);
                                        break;
                                    }
                                }
                            }
                        }
                        // Fallback: pick up to 2 available buttons so a message is always sent
                        for (int i = 0; i < sg.imageButtons.Count && picked.Count < 2; i++)
                        {
                            var btn = sg.imageButtons[i];
                            if (btn == null || picked.Contains(btn)) continue;
                            string spName = btn.spiritGuideImage?.sprite?.name ?? $"img{i}";
                            picked.Add(btn);
                            pickedNames.Add(spName);
                        }
                    }

                    if (picked.Count > 0)
                    {
                        foreach (var btn in picked)
                            sg.SelectImage(btn);
                        sg.SendMessageToSelectedPlayer();
                        try { sg.CloseSpiritGuidePanel(false); } catch { }
                        LastStatusMessage = $"Sent Influencer msg to {ColorHelper.GetPlayerLabel(target)}: {string.Join(", ", pickedNames)}";
                        CurrentActivity = "Sent Influencer msg";
                        RoundMemory.RecordEvent($"[Influencer Sent] To {ColorHelper.GetPlayerLabel(target)}: {string.Join(", ", pickedNames)}");
                        Logger?.LogInfo($"[Influencer] {LastStatusMessage}");
                    }
                }
                catch (Exception ex)
                {
                    Logger?.LogWarning($"[Influencer] Send message error: {ex.Message}");
                }
            }
        }
    }
}
