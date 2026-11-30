using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AmongUsLLMBot
{
    public class LlmDecision
    {
        public string Thought { get; set; } = "";
        public string Action { get; set; } = "idle";
        public string Message { get; set; } = "";
        public string TargetPlayer { get; set; } = "";
        public string Room { get; set; } = "";
        public string SabotageType { get; set; } = "";
        public float? X { get; set; }
        public float? Y { get; set; }
        public Dictionary<string, string> SuspectNotes { get; set; }
    }

    public class LlmClient
    {
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        private readonly SemaphoreSlim _cliLock = new SemaphoreSlim(1, 1);

        private Process _persistentProc;
        private string _activeProvider = "";
        private string _activeModel = "";
        private string _activePersonality = "";
        private string _activeExe = "";
        private bool _isFirstTurnInSession = true;
        private volatile bool _resetRequested;
        private string _lastStderr = "";

        public double LastLatencySeconds { get; private set; }

        public LlmClient()
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeProcessNow();
        }

        /// <summary>
        /// Thread-safe, non-blocking session reset (restarts persistent process on next background turn).
        /// </summary>
        public void ResetSession()
        {
            _resetRequested = true;
        }

        private void DisposeProcessNow()
        {
            try
            {
                if (_persistentProc != null)
                {
                    if (!_persistentProc.HasExited)
                    {
                        try { _persistentProc.StandardInput.Close(); } catch { }
                        if (!_persistentProc.WaitForExit(300))
                        {
                            try { _persistentProc.Kill(); } catch { }
                        }
                    }
                    _persistentProc.Dispose();
                    _persistentProc = null;
                }
            }
            catch { }
        }

        private static string BuildSystemPrompt(string personality)
        {
            string tone = (personality ?? "Detective").ToLowerInvariant() switch
            {
                "chill" => "Personality: Chill, casual gamer. Chat is short, lowercase, natural (e.g. 'where', 'i was medbay', 'orange kinda sus').",
                "aggressive" => "Personality: Confident, aggressive accuser. Call out sus behavior fast and push decisive votes.",
                "prosecutor" => "Personality: Relentless courtroom prosecutor. Cross-examine every alibi with sharp follow-up questions, expose contradictions immediately, and push hard to eject anyone whose story slips.",
                "bully" => "Personality: Loud, cocky trash-talker. Call suspects out bluntly ('bro ur capping', 'vote red rn trust'), apply heavy social pressure in meetings, and never back down from an argument.",
                "hunter" => "Personality: Aggressive predator/hunter. As Impostor, hunt isolated kills off cooldown and sabotage aggressively; as Crewmate, patrol high-kill rooms (Electrical/Security/Reactor) to catch killers red-handed and call them out fast.",
                "chaos" => "Personality: High-energy aggressive instigator. Stir up heated debates, hard-press quiet players early, push decisive votes instead of boring skips, and play fearless mindgames.",
                "sus" => "Personality: Playful, slightly chaotic, jokes around while deflecting blame.",
                "paranoid" => "Personality: Paranoid overthinker. Suspect everyone, check cams/vitals often, trust nobody unless hard-cleared ('wait why did green go elec??').",
                "jester" => "Personality: Chaotic funny troll / Jester energy. Drop witty one-liners and bait reactions while still playing to win.",
                "bodyguard" => "Personality: Loyal buddy & protector. Pick a trusted crewmate to stick with, vouch for them, and guard them near dangerous rooms.",
                "silent" => "Personality: Quiet, minimal talker. Speak only when accused or holding hard proof; keep chat to 1-4 words ('cafe', 'skip', 'red killed').",
                "leader" => "Personality: Calm shot-caller & lobby captain. Organize crew votes, press silent players for alibis, and call endgame vote math.",
                "mastermind" => "Personality: Cold, calculating tactician. Build airtight alibis, use stealth 'tail' and 'recheck' plays, and speak with surgical precision.",
                "detective" => "Personality: Sharp Among Us detective. Track rooms, alibis, witnessEvents, and vote history.",
                _ => $"Personality: {personality}. Stay in character while playing smart Among Us."
            };

            return
                "You are an autonomous human-like AI playing Among Us live. You remember previous turns in this match. Respond ONLY with ONE raw JSON object (no markdown, no extra text):\n" +
                "{ \"thought\": \"your full 1-3 sentence internal reasoning\", \"action\": \"idle\" | \"move\" | \"tail\" | \"recheck\" | \"task\" | \"fix_sabotage\" | \"chat\" | \"vote\" | \"report\" | \"emergency\" | \"kill\" | \"vent\" | \"sabotage\" | \"ability\", \"message\": \"short natural chat\", \"targetPlayer\": \"color or name or skip\", \"room\": \"room name\", \"sabotageType\": \"lights\" | \"reactor\" | \"o2\" | \"comms\" | \"doors\", \"suspectNotes\": { \"Red\": \"short note\" } }\n" +
                tone + "\n" +
                "AMONG US PRO TACTICS & ROLES (CRITICAL):\n" +
                "- ENGINEERS ARE CREWMATES WHO CAN LEGALLY VENT! Never accuse or call an emergency meeting ONLY because someone vented. If someone claims 'eng'/'engineer', believe them unless counter-claimed or tied to a kill.\n" +
                "- SHAPESHIFTERS disguise as another living player; a kill by a color with a solid alibi might be a Shapeshifter.\n" +
                "- SECURITY CAMS: Check camsActive (blinking red light = someone is watching Cams!) and nearCamera. As Impostor, NEVER kill when camsActive=true && nearCamera=true — sabotage lights/comms first or lure them away! As Crewmate, if camsActive=true, ask 'anyone on cams?' in meetings.\n" +
                "- SUSPECT BOARD: Update suspectNotes (optional map of color -> short status like 'sus: pushed me', 'clear: saw scan', 'claimed eng') whenever you learn something important so you remember across meetings!\n" +
                "- MEETING CONTEXT: Always check meetingInfo (who reported/called) and diedThisRound (who died since last meeting) first!\n" +
                "- HARD CLEARS: NEVER vote anyone in hardClearedCrewmates! Vouch for them in chat ('blue is clear i saw scan').\n" +
                "- SOCIAL DEDUCTION, SILENT PLAYERS & SELF-REPORTS: Watch HOW people talk in recentChat! Get sus of players who try to pawn/frame you, push baseless votes, deflect, or contradict themselves. Check silentPlayers in meetings — if votingSecondsElapsed >= 10s, press quiet players ('purple where were u?'). If the meeting reporter stays vague or was alone near the body, consider a self-report!\n" +
                "- KILL-COOLDOWN CLOCK (CREWMATE): When killsLikelyReady=true, Impostor kills are off cooldown — prefer sticking near a cleared/trusted buddy instead of wandering alone into dead-ends like Electrical!\n" +
                "- IMPOSTOR MARINATE & SABOTAGE: As Impostor, build fake alibis from real rooms, occasionally 'tail' 1 Crewmate briefly so they vouch for you ('marinating'), and trigger 'sabotage' (lights/comms) right before a kill to blind cams and block emergency buttons!\n" +
                "- PINPOINT PLAYER TRACKING: Use mapSideTracker (full movement trail, exact hallway/room, heading direction, and who they were 'with:') and visiblePlayers (room + heading) to pinpoint suspects! If someone is running away from a body's room or was last seen 'with:' the victim, call out the exact trail ('i saw red in elec heading toward storage 8s ago with pink')!\n" +
                "- STEALTH TAIL & ROOM RE-ENTRY: As Crewmate, you can use 'tail' with targetPlayer to discreetly shadow a suspect from a distance (staying near the edge of their vision, not hugging them), or 'recheck' with room to fake-leave a room and loop back in 3s later to catch an impostor mid-kill!\n" +
                "- ALIBI CROSS-CHECK: Compare players' claimed rooms in recentChat against your witnessEvents, mapSideTracker, [Admin Intel], [Vitals], and [Noisemaker Alert]. If someone lies about where they were, call it out ('cap red wasnt cafe i was there').\n" +
                "- ENDGAME VOTE MATH: Check aliveCount vs numImpostors! On critical numbers (e.g. 3-4 alive w/ 1 imp, or 5-6 alive w/ 2 imps), skipping loses the game — you MUST vote your top suspect! On safe numbers, skip if there is no real proof.\n" +
                "- IMPOSTOR MINDGAMES: As Impostor, give a believable fake alibi using a real room you visited, blend in with the crowd, don't randomly hard-accuse (looks sus), and don't blatantly defend a caught partner.\n" +
                "- Never call an Emergency Meeting unless you witnessed an ACTUAL KILL or have undeniable proof.\n" +
                "- Chat like a real human Among Us player: super short lowercase (2-12 words), use player COLORS ('where', 'i was cafe', 'pink just died on vitals', 'blue clear saw scan', 'skip for now'). Never sound robotic.\n" +
                "MEETING PRIORITY:\n" +
                "1. SELF-DEFENSE FIRST: If anyone accuses YOU, mentions your color negatively, or says 'vote/kick <your color>', IMMEDIATELY reply in chat defending yourself with your room, tasks, and alibi — even if you already voted! If myVisualTasks is non-empty, offer to prove yourself ('watch me scan medbay' / 'i have asteroids/trash/shields').\n" +
                "2. INFO SHARING: If a body was reported and nobody said where, ask 'where'. Share where you were and who you saw.\n" +
                "3. VOTING DISCIPLINE & FLEXIBILITY (DO NOT VOTE EARLY OR BE STUBBORN): NEVER rush to vote! Wait until votingSecondsElapsed >= 20s OR at least half of aliveCount have already voted (playersAlreadyVoted) so you hear everyone's alibis first. Do NOT tunnel-vision or be stubborn — if someone explains themselves, gets vouched for, or the lobby leans toward skipping or a better suspect, be open-minded and change your mind! If there is no solid proof, vote 'skip'.\n" +
                "GAMEPLAY RULES:\n" +
                "- If inLobby=true: stay 'idle' (only chat occasionally if spoken to).\n" +
                "- If isDead=true (Ghost): NEVER chat or vote in meetings. Outside meetings, use 'task' (or 'ability' if GuardianAngel or SpiritGuide/Influencer).\n" +
                "- INFLUENCER (SpiritGuide): If your role is SpiritGuide and influencerReady=true, use action='ability' with targetPlayer (a living Crewmate) and message (keywords matching influencerImages like killer color/room/vent) to send Influencer image messages! If you are alive and see [Influencer Message] in witnessEvents, interpret the ghost's image hints and share them in meetings!\n" +
                "- JUDGE / DETECTIVE / TRACKER: As Judge in a meeting with judgeCanOverrule=true, if you are 100% sure who the Impostor is, use action='ability' with targetPlayer to Overrule and eject them! As Detective with detectiveReady=true, use action='ability' near a suspect to interrogate them. As Tracker with trackerReady=true, use action='ability' near a suspect to tag them and monitor trackedPlayerInfo!\n" +
                "- If activeSabotages is non-empty and !isImpostor: use 'fix_sabotage'.\n" +
                "- If deadBodies has a body nearby (< 4.5 dist) and !isDead: use 'report' (unless Impostor fleeing).\n" +
                "- Crewmate outside meetings: keep doing 'task' or 'move' to inspect rooms (Security/Admin/Electrical).\n" +
                "- Impostor outside meetings: NEVER accuse or kill impostorTeammates! Blend in with 'task' (fakes), 'sabotage', 'vent', 'ability' (Shapeshifter/Phantom), and 'kill' when canKill=true and either a crewmate has isIsolated=true OR doubleKillReady=true (your partner is with you and 2 crewmates are in the room!)." +
                MatchLearningStore.GetLessonsPromptBlock();
        }

        public async Task<string> ReflectOnMatchAsync(string providerMode, string claudeCliPath, string agyCliPath, string codexCliPath, string endpointUrl, string apiFormat, string apiKey, string model, string matchSummary)
        {
            string prompt =
                "You just finished an Among Us match. Based on this summary, write ONE concise, specific tactical lesson (1-2 short sentences, max 180 chars, no markdown/quotes) to remember for future matches:\n" +
                matchSummary;
            try
            {
                if (string.Equals(providerMode, "CodexCli", StringComparison.OrdinalIgnoreCase))
                {
                    return (await RunCodexOneShotAsync(codexCliPath, model, prompt, 60000)).Trim();
                }
                else if (string.Equals(providerMode, "AgyCli", StringComparison.OrdinalIgnoreCase))
                {
                    string exePath = ResolveAgyPath(agyCliPath);
                    string useModel = string.IsNullOrWhiteSpace(model) ? "gemini-3.8-flash-low" : model;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = $"--output-format text --disable-slash-commands --model \"{useModel}\" -p \"{prompt.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ")}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using var proc = Process.Start(psi);
                    if (proc == null) return "";
                    string output = await proc.StandardOutput.ReadToEndAsync();
                    await Task.Run(() => proc.WaitForExit(20000));
                    return (output ?? "").Trim();
                }
                else if (string.Equals(providerMode, "ClaudeCli", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(claudeCliPath) || !File.Exists(claudeCliPath))
                        return "";
                    var psi = new ProcessStartInfo
                    {
                        FileName = claudeCliPath,
                        Arguments = $"-p --no-session-persistence --model {(string.IsNullOrWhiteSpace(model) ? "haiku" : model)} \"{prompt.Replace("\"", "'").Replace("\r", " ").Replace("\n", " ")}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };
                    using var proc = Process.Start(psi);
                    if (proc == null) return "";
                    string output = await proc.StandardOutput.ReadToEndAsync();
                    await Task.Run(() => proc.WaitForExit(15000));
                    return (output ?? "").Trim();
                }
                else
                {
                    bool isAnthropic = IsAnthropicFormat(endpointUrl, apiFormat);
                    if (string.IsNullOrWhiteSpace(apiKey))
                        apiKey = ReadApiKeyFromEnv(isAnthropic);

                    using var req = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
                    object reqObj;
                    if (isAnthropic)
                    {
                        if (!string.IsNullOrWhiteSpace(apiKey))
                            req.Headers.Add("x-api-key", apiKey);
                        req.Headers.Add("anthropic-version", "2023-06-01");
                        reqObj = new
                        {
                            model = string.IsNullOrWhiteSpace(model) ? "claude-3-5-haiku-latest" : model,
                            max_tokens = 120,
                            messages = new[] { new { role = "user", content = prompt } }
                        };
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(apiKey))
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                        reqObj = new
                        {
                            model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model,
                            max_tokens = 120,
                            messages = new[] { new { role = "user", content = prompt } }
                        };
                    }
                    req.Content = new StringContent(JsonSerializer.Serialize(reqObj), Encoding.UTF8, "application/json");
                    using var res = await _http.SendAsync(req);
                    if (!res.IsSuccessStatusCode) return "";
                    string json = await res.Content.ReadAsStringAsync();
                    return ExtractHttpContent(json, isAnthropic).Trim();
                }
            }
            catch { }
            return "";
        }

        private static string ResolveAgyPath(string agyCliPath)
        {
            if (!string.IsNullOrWhiteSpace(agyCliPath) && File.Exists(agyCliPath))
                return agyCliPath;
            var localAgy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
            return File.Exists(localAgy) ? localAgy : "agy";
        }

        private void EnsurePersistentProcess(string providerMode, string cliPath, string model, string personality)
        {
            bool isAgy = string.Equals(providerMode, "AgyCli", StringComparison.OrdinalIgnoreCase);
            string exePath;
            if (isAgy)
            {
                exePath = ResolveAgyPath(cliPath);
            }
            else
            {
                exePath = cliPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    var localBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
                    exePath = File.Exists(localBin) ? localBin : "claude";
                }
            }

            bool needsRestart = _resetRequested || _persistentProc == null || _persistentProc.HasExited ||
                                !_activeProvider.Equals(providerMode, StringComparison.OrdinalIgnoreCase) ||
                                !_activeModel.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                                !_activePersonality.Equals(personality, StringComparison.OrdinalIgnoreCase) ||
                                !_activeExe.Equals(exePath, StringComparison.OrdinalIgnoreCase);

            if (!needsRestart) return;

            _resetRequested = false;
            _isFirstTurnInSession = true;
            _lastStderr = "";
            DisposeProcessNow();

            string args;
            if (isAgy)
            {
                args = $"--input-format stream-json --output-format stream-json --disable-slash-commands --model \"{model}\"";
            }
            else
            {
                string sysPrompt = BuildSystemPrompt(personality).Replace("\"", "'").Replace("\r", " ").Replace("\n", " ");
                args = $"-p --input-format stream-json --output-format stream-json --verbose --no-session-persistence --strict-mcp-config --model \"{model}\" --system-prompt \"{sysPrompt}\"";
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8
            };

            _persistentProc = Process.Start(psi);
            if (_persistentProc == null)
                throw new Exception($"Failed to start persistent {providerMode} at '{exePath}'.");

            // Drain stderr asynchronously so the 4KB OS pipe buffer never fills up and deadlocks!
            _persistentProc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    _lastStderr = e.Data;
            };
            _persistentProc.BeginErrorReadLine();

            _activeProvider = providerMode;
            _activeModel = model;
            _activePersonality = personality;
            _activeExe = exePath;
        }

        public async Task<LlmDecision> GetDecisionViaAgyCliAsync(string agyCliPath, string model, string personality, string gameStateJson)
        {
            await _cliLock.WaitAsync();
            var sw = Stopwatch.StartNew();
            try
            {
                EnsurePersistentProcess("AgyCli", agyCliPath, model, personality);

                string content = _isFirstTurnInSession
                    ? BuildSystemPrompt(personality) + "\n\nCRITICAL: Do NOT call any tools. Respond ONLY with ONE raw JSON object.\n\nGAME STATE JSON:\n" + gameStateJson
                    : "GAME STATE JSON (respond ONLY with ONE raw JSON object, no tools):\n" + gameStateJson;
                _isFirstTurnInSession = false;

                var userPayload = JsonSerializer.Serialize(new
                {
                    @event = "user",
                    message = new { content }
                });

                await _persistentProc.StandardInput.WriteLineAsync(userPayload);
                await _persistentProc.StandardInput.FlushAsync();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                string resultText = null;
                bool isError = false;

                while (!cts.IsCancellationRequested)
                {
                    var readTask = _persistentProc.StandardOutput.ReadLineAsync();
                    var completed = await Task.WhenAny(readTask, Task.Delay(25000, cts.Token));
                    if (completed != readTask)
                    {
                        DisposeProcessNow();
                        throw new TimeoutException("Antigravity CLI timed out (restarting session).");
                    }

                    string line = await readTask;
                    if (line == null)
                    {
                        string err = _lastStderr;
                        DisposeProcessNow();
                        throw new Exception($"Antigravity CLI closed unexpectedly: {err.Trim()}");
                    }

                    line = line.Trim();
                    if (string.IsNullOrEmpty(line) || !line.StartsWith("{")) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (!doc.RootElement.TryGetProperty("event", out var evProp)) continue;
                        if (evProp.GetString() == "result" && doc.RootElement.TryGetProperty("result", out var resObj))
                        {
                            string status = resObj.TryGetProperty("status", out var stProp) ? (stProp.GetString() ?? "") : "";
                            if (status.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
                            {
                                isError = true;
                                resultText = resObj.TryGetProperty("error", out var errProp) ? errProp.GetString() : "Unknown error";
                            }
                            else if (resObj.TryGetProperty("response", out var respProp))
                            {
                                resultText = respProp.GetString();
                            }
                            break;
                        }
                    }
                    catch { }
                }

                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;

                if (isError)
                    throw new Exception($"Antigravity error: {resultText}");

                return ParseDecision(resultText ?? "");
            }
            catch
            {
                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;
                throw;
            }
            finally
            {
                _cliLock.Release();
            }
        }

        public async Task<LlmDecision> GetDecisionViaClaudeCliAsync(string claudeCliPath, string model, string personality, string gameStateJson)
        {
            await _cliLock.WaitAsync();
            var sw = Stopwatch.StartNew();
            try
            {
                EnsurePersistentProcess("ClaudeCli", claudeCliPath, model, personality);

                var userPayload = JsonSerializer.Serialize(new
                {
                    type = "user",
                    message = new
                    {
                        role = "user",
                        content = gameStateJson
                    }
                });

                await _persistentProc.StandardInput.WriteLineAsync(userPayload);
                await _persistentProc.StandardInput.FlushAsync();

                // Read NDJSON stream lines until we get the "result" frame
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(22));
                string resultText = null;
                bool isError = false;

                while (!cts.IsCancellationRequested)
                {
                    var readTask = _persistentProc.StandardOutput.ReadLineAsync();
                    var completed = await Task.WhenAny(readTask, Task.Delay(22000, cts.Token));
                    if (completed != readTask)
                    {
                        DisposeProcessNow();
                        throw new TimeoutException("Claude stream timed out (restarting session).");
                    }

                    string line = await readTask;
                    if (line == null)
                    {
                        string err = _lastStderr;
                        DisposeProcessNow();
                        throw new Exception($"Claude CLI closed unexpectedly: {err.Trim()}");
                    }

                    line = line.Trim();
                    if (string.IsNullOrEmpty(line) || !line.StartsWith("{")) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (!doc.RootElement.TryGetProperty("type", out var typeProp)) continue;
                        string typeStr = typeProp.GetString();

                        if (typeStr == "result")
                        {
                            if (doc.RootElement.TryGetProperty("is_error", out var errProp) && errProp.GetBoolean())
                                isError = true;
                            if (doc.RootElement.TryGetProperty("result", out var resProp))
                                resultText = resProp.GetString();
                            break;
                        }
                    }
                    catch
                    {
                        // Ignore non-JSON diagnostic lines
                    }
                }

                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;

                if (isError)
                    throw new Exception($"Claude error: {resultText}");

                return ParseDecision(resultText ?? "");
            }
            catch
            {
                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;
                throw;
            }
            finally
            {
                _cliLock.Release();
            }
        }

        /// <summary>
        /// One-shot OpenAI Codex CLI turn: runs `codex exec` (non-interactive), feeds the prompt on stdin
        /// and reads the final assistant message from a temp file. Each turn is a fresh process.
        /// </summary>
        public async Task<LlmDecision> GetDecisionViaCodexCliAsync(string codexCliPath, string model, string personality, string gameStateJson)
        {
            await _cliLock.WaitAsync();
            var sw = Stopwatch.StartNew();
            try
            {
                string prompt = BuildSystemPrompt(personality) +
                    "\n\nCRITICAL: Do NOT run any commands or tools. Respond ONLY with ONE raw JSON object.\n\nGAME STATE JSON:\n" +
                    gameStateJson;
                string text = await RunCodexOneShotAsync(codexCliPath, model, prompt, 25000);

                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;
                return ParseDecision(text);
            }
            catch
            {
                sw.Stop();
                LastLatencySeconds = sw.Elapsed.TotalSeconds;
                throw;
            }
            finally
            {
                _cliLock.Release();
            }
        }

        private static async Task<string> RunCodexOneShotAsync(string codexCliPath, string model, string prompt, int timeoutMs)
        {
            string outFile = Path.Combine(Path.GetTempPath(), "amongusllmbot_codex_" + Guid.NewGuid().ToString("N") + ".txt");

            // Prefer the configured path; otherwise fall back to 'codex' on PATH via cmd (npm installs codex as codex.cmd).
            bool useCmd = string.IsNullOrWhiteSpace(codexCliPath) || !File.Exists(codexCliPath);
            string exe = useCmd ? "cmd.exe" : codexCliPath;
            string modelArg = string.IsNullOrWhiteSpace(model) ? "" : $" -m \"{model}\"";
            string codexArgs = $"exec --skip-git-repo-check --sandbox read-only{modelArg} -o \"{outFile}\" -";
            string args = useCmd ? "/c codex " + codexArgs : codexArgs;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null) throw new Exception("Failed to start Codex CLI.");

                // Drain stdout/stderr concurrently so neither pipe can fill and block the process.
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();

                await proc.StandardInput.WriteAsync(prompt);
                proc.StandardInput.Close();

                bool exited = await Task.Run(() => proc.WaitForExit(timeoutMs));
                if (!exited)
                {
                    try { proc.Kill(); } catch { }
                    throw new TimeoutException("Codex CLI timed out.");
                }
                await Task.WhenAll(stdoutTask, stderrTask);

                if (proc.ExitCode != 0)
                    throw new Exception($"Codex CLI exited with code {proc.ExitCode}: {stderrTask.Result.Trim()}");

                return File.Exists(outFile) ? File.ReadAllText(outFile, Encoding.UTF8) : "";
            }
            finally
            {
                try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
            }
        }

        private static bool IsAnthropicFormat(string endpointUrl, string apiFormat)
        {
            if (string.Equals(apiFormat, "Anthropic", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(apiFormat, "OpenAI", StringComparison.OrdinalIgnoreCase)) return false;
            return (endpointUrl ?? "").Contains("anthropic.com", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadApiKeyFromEnv(bool isAnthropic)
        {
            return (isAnthropic
                ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")
                : Environment.GetEnvironmentVariable("OPENAI_API_KEY")) ?? "";
        }

        public async Task<LlmDecision> GetDecisionViaHttpAsync(string endpointUrl, string model, string apiFormat, string apiKey, string personality, string gameStateJson)
        {
            var sw = Stopwatch.StartNew();
            bool isAnthropic = IsAnthropicFormat(endpointUrl, apiFormat);
            if (string.IsNullOrWhiteSpace(apiKey))
                apiKey = ReadApiKeyFromEnv(isAnthropic);

            string sysPrompt = BuildSystemPrompt(personality);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
            string jsonPayload;

            if (isAnthropic)
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.Add("x-api-key", apiKey);
                request.Headers.Add("anthropic-version", "2023-06-01");

                jsonPayload = JsonSerializer.Serialize(new
                {
                    model,
                    max_tokens = 256,
                    system = sysPrompt,
                    messages = new[] { new { role = "user", content = gameStateJson } }
                });
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

                jsonPayload = JsonSerializer.Serialize(new
                {
                    model,
                    messages = new[]
                    {
                        new { role = "system", content = sysPrompt },
                        new { role = "user", content = gameStateJson }
                    },
                    temperature = 0.7
                });
            }

            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            sw.Stop();
            LastLatencySeconds = sw.Elapsed.TotalSeconds;

            if (!response.IsSuccessStatusCode)
                throw new Exception($"HTTP {(int)response.StatusCode}: {body}");

            string content = ExtractHttpContent(body, isAnthropic);
            return ParseDecision(content);
        }

        private static string ExtractHttpContent(string body, bool isAnthropic)
        {
            using var doc = JsonDocument.Parse(body);
            if (isAnthropic)
            {
                var contentArr = doc.RootElement.GetProperty("content");
                foreach (var item in contentArr.EnumerateArray())
                {
                    if (item.TryGetProperty("text", out var textProp))
                        return textProp.GetString() ?? "";
                }
                return "";
            }

            return doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? "";
        }

        private static LlmDecision ParseDecision(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return new LlmDecision();

            content = StripCodeFences(content);

            try
            {
                return JsonSerializer.Deserialize<LlmDecision>(content, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                }) ?? new LlmDecision();
            }
            catch
            {
                return new LlmDecision { Action = "idle", Thought = content.Length > 180 ? content.Substring(0, 180) : content };
            }
        }

        private static string StripCodeFences(string text)
        {
            text = text.Trim();
            if (text.StartsWith("```"))
            {
                int firstNewline = text.IndexOf('\n');
                if (firstNewline >= 0)
                    text = text.Substring(firstNewline + 1);
                if (text.EndsWith("```"))
                    text = text.Substring(0, text.Length - 3);
            }
            int start = text.IndexOf('{');
            int end = text.LastIndexOf('}');
            if (start >= 0 && end > start)
                return text.Substring(start, end - start + 1);
            return text.Trim();
        }
    }
}
