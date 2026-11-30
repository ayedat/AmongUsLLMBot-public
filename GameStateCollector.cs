using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;

namespace AmongUsLLMBot
{
    public static class GameStateCollector
    {
        public static string CaptureState(string currentActivity)
        {
            var local = PlayerControl.LocalPlayer;
            if (local == null) return "{}";

            Vector2 selfPos = local.GetTruePosition();
            bool isImpostor = local.Data?.Role?.IsImpostor ?? false;
            bool isDead = local.Data?.IsDead ?? false;
            bool inMeeting = MeetingHud.Instance != null;
            string roleName = local.Data?.Role != null ? local.Data.Role.Role.ToString() : "Unknown";
            string selfRoom = Navigator.GetRoomName(selfPos);

            // Collect living players for isolation check + endgame vote math
            var allLiving = new List<PlayerControl>();
            int deadCount = 0;
            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null) continue;
                if (p.Data.IsDead) deadCount++;
                else allLiving.Add(p);
            }

            var players = new List<object>();
            var impostorTeammates = new List<string>();
            bool partnerNearby = false;
            int nearbyCrewCount = 0;

            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null) continue;
                Vector2 pPos = p.GetTruePosition();
                float dist = Vector2.Distance(selfPos, pPos);
                string color = ColorHelper.GetPlayerColor(p);
                bool pIsImp = p.Data.Role?.IsImpostor ?? false;

                if (isImpostor && p != local && pIsImp)
                {
                    impostorTeammates.Add($"{p.Data.PlayerName} ({color})");
                    if (!p.Data.IsDead && !inMeeting && dist < 6.5f && Navigator.HasLineOfSight(selfPos, pPos))
                        partnerNearby = true;
                }
                else if (isImpostor && p != local && !p.Data.IsDead && !pIsImp && !inMeeting)
                {
                    if (dist < 6.5f && Navigator.HasLineOfSight(selfPos, pPos))
                        nearbyCrewCount++;
                }

                // Outside meetings, only expose players within realistic sight range (or all dead/alive status in meetings)
                bool visible = inMeeting || p == local || (dist < 8.5f && Navigator.HasLineOfSight(selfPos, pPos));
                if (!visible && !inMeeting) continue;

                // For Impostor: compute whether this crewmate is isolated (no other living witness within 7.5f LOS)
                bool isIsolated = false;
                if (isImpostor && p != local && !p.Data.IsDead && !pIsImp && !inMeeting)
                {
                    isIsolated = true;
                    foreach (var other in allLiving)
                    {
                        if (other == local || other == p) continue;
                        if (other.Data.Role?.IsImpostor ?? false) continue;
                        if (Vector2.Distance(pPos, other.transform.position) < 7.5f &&
                            Navigator.HasLineOfSight(pPos, other.transform.position))
                        {
                            isIsolated = false;
                            break;
                        }
                    }
                }

                Vector2 pVel = p.MyPhysics != null ? p.MyPhysics.Velocity : Vector2.zero;
                players.Add(new
                {
                    name = p.Data.PlayerName,
                    color,
                    isDead = p.Data.IsDead,
                    inVent = p.inVent,
                    room = Navigator.GetDetailedLocation(pPos),
                    heading = p.Data.IsDead ? "" : Navigator.GetHeadingSummary(pPos, pVel),
                    distance = MathF.Round(dist, 1),
                    isIsolated
                });
            }

            var deadBodies = new List<object>();
            var bodies = UnityEngine.Object.FindObjectsOfType<DeadBody>();
            if (bodies != null)
            {
                foreach (var body in bodies)
                {
                    if (body == null) continue;
                    Vector2 bPos = body.transform.position;
                    float dist = Vector2.Distance(selfPos, bPos);
                    if (!inMeeting && (dist > 8.5f || !Navigator.HasLineOfSight(selfPos, bPos))) continue;

                    var victimData = GameData.Instance?.GetPlayerById(body.ParentId);
                    string vName = victimData?.PlayerName ?? $"Player{body.ParentId}";
                    string vColor = ColorHelper.GetColorName(victimData?.DefaultOutfit?.ColorId ?? -1);
                    deadBodies.Add(new
                    {
                        victimName = vName,
                        victimColor = vColor,
                        room = Navigator.GetRoomName(bPos),
                        distance = MathF.Round(dist, 1)
                    });
                }
            }

            var tasks = new List<object>();
            var activeSabotages = new List<object>();
            var myVisualTasks = new List<string>();
            bool visualsOn = false;
            try
            {
                visualsOn = GameOptionsManager.Instance?.CurrentGameOptions?.GetBool(AmongUs.GameOptions.BoolOptionNames.VisualTasks) ?? false;
            }
            catch { }

            if (local.myTasks != null)
            {
                foreach (var task in local.myTasks)
                {
                    if (task == null || task.IsComplete) continue;

                    bool isSabotage = IsSabotageTask(task.TaskType);
                    if (Navigator.TryFindTaskConsole(task, selfPos, out Vector2 tPos, out string tRoom, out _))
                    {
                        var entry = new
                        {
                            type = task.TaskType.ToString(),
                            room = tRoom,
                            distance = MathF.Round(Vector2.Distance(selfPos, tPos), 1)
                        };
                        if (isSabotage) activeSabotages.Add(entry);
                        else
                        {
                            tasks.Add(entry);
                            if (visualsOn && !isImpostor && IsVisualTask(task.TaskType))
                                myVisualTasks.Add($"{task.TaskType} ({tRoom})");
                        }
                    }
                    else if (isSabotage)
                    {
                        activeSabotages.Add(new { type = task.TaskType.ToString(), room = "Unknown" });
                    }
                }
            }

            var nearbyVents = new List<object>();
            if (ShipStatus.Instance != null && ShipStatus.Instance.AllVents != null && !inMeeting)
            {
                foreach (var v in ShipStatus.Instance.AllVents)
                {
                    if (v == null) continue;
                    float dist = Vector2.Distance(selfPos, v.transform.position);
                    if (dist < 5.0f)
                    {
                        nearbyVents.Add(new { id = v.Id, room = Navigator.GetRoomName(v.transform.position), distance = MathF.Round(dist, 1) });
                    }
                }
            }

            object gameSettings = null;
            try
            {
                var opts = GameOptionsManager.Instance?.CurrentGameOptions;
                if (opts != null)
                {
                    gameSettings = new
                    {
                        mapId = opts.MapId,
                        numImpostors = opts.NumImpostors,
                        killCooldown = MathF.Round(opts.GetFloat(AmongUs.GameOptions.FloatOptionNames.KillCooldown), 1),
                        playerSpeed = MathF.Round(opts.GetFloat(AmongUs.GameOptions.FloatOptionNames.PlayerSpeedMod), 2),
                        confirmEjects = opts.GetBool(AmongUs.GameOptions.BoolOptionNames.ConfirmImpostor),
                        visualTasks = opts.GetBool(AmongUs.GameOptions.BoolOptionNames.VisualTasks),
                        anonymousVotes = opts.GetBool(AmongUs.GameOptions.BoolOptionNames.AnonymousVotes),
                        discussionTime = opts.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime),
                        votingTime = opts.GetInt(AmongUs.GameOptions.Int32OptionNames.VotingTime)
                    };
                }
            }
            catch { }

            // Check Security Cams state (red blinking light = someone is watching cams!)
            bool camsActive = false;
            bool nearCamera = false;
            try
            {
                if (ShipStatus.Instance != null)
                {
                    if (ShipStatus.Instance.Systems != null &&
                        ShipStatus.Instance.Systems.TryGetValue(SystemTypes.Security, out var secObj))
                    {
                        var sec = secObj.TryCast<SecurityCameraSystemType>();
                        if (sec != null) camsActive = sec.InUse;
                    }

                    if (ShipStatus.Instance.AllCameras != null && !inMeeting)
                    {
                        foreach (var cam in ShipStatus.Instance.AllCameras)
                        {
                            if (cam != null && Vector2.Distance(selfPos, cam.transform.position) < 5.5f)
                            {
                                nearCamera = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            int playersAlreadyVoted = 0;
            float votingSecondsElapsed = 0f;
            var silentPlayers = new List<string>();
            float killCdSetting = 25f;
            try
            {
                killCdSetting = GameOptionsManager.Instance?.CurrentGameOptions?.GetFloat(AmongUs.GameOptions.FloatOptionNames.KillCooldown) ?? 25f;
            }
            catch { }
            float secondsSinceRoundStart = MathF.Max(0f, Time.time - RoundMemory.RoundStartTime);

            if (inMeeting && MeetingHud.Instance != null)
            {
                try
                {
                    int discTime = GameOptionsManager.Instance?.CurrentGameOptions?.GetInt(AmongUs.GameOptions.Int32OptionNames.DiscussionTime) ?? 0;
                    votingSecondsElapsed = MathF.Max(0f, MeetingHud.Instance.discussionTimer - discTime);
                    if (MeetingHud.Instance.playerStates != null)
                    {
                        foreach (var ps in MeetingHud.Instance.playerStates)
                        {
                            if (ps != null && !ps.AmDead && ps.DidVote)
                                playersAlreadyVoted++;
                        }
                    }
                    foreach (var lp in allLiving)
                    {
                        if (lp != local && !RoundMemory.HasSpokenThisMeeting(lp.PlayerId))
                            silentPlayers.Add(ColorHelper.GetPlayerColor(lp));
                    }
                }
                catch { }
            }

            bool influencerReady = false;
            var influencerImages = new List<string>();
            bool judgeCanOverrule = false;
            bool detectiveReady = false;
            bool trackerReady = false;
            string trackedPlayerInfo = "";
            if (local.Data?.Role != null)
            {
                try
                {
                    var rType = local.Data.Role.Role;
                    if (rType == AmongUs.GameOptions.RoleTypes.SpiritGuide)
                    {
                        var sg = local.Data.Role.TryCast<SpiritGuideRole>();
                        if (sg != null)
                        {
                            influencerReady = !sg.IsCoolingDown && !sg.SendingImage;
                            if (sg.imageButtons != null)
                            {
                                for (int i = 0; i < sg.imageButtons.Count; i++)
                                {
                                    var sp = sg.imageButtons[i]?.spiritGuideImage?.sprite;
                                    if (sp != null && !string.IsNullOrWhiteSpace(sp.name))
                                        influencerImages.Add(sp.name);
                                }
                            }
                        }
                    }
                    else if (rType == AmongUs.GameOptions.RoleTypes.Judge)
                    {
                        var jr = local.Data.Role.TryCast<JudgeRole>();
                        if (jr != null)
                            judgeCanOverrule = inMeeting && jr.HasAnOverruleUse && !jr.HasAlreadyOverruledThisMeeting && !jr.IsBlockedByTasks();
                    }
                    else if (rType == AmongUs.GameOptions.RoleTypes.Detective)
                    {
                        var dr = local.Data.Role.TryCast<DetectiveRole>();
                        if (dr != null)
                            detectiveReady = !inMeeting && !dr.IsCoolingDown;
                    }
                    else if (rType == AmongUs.GameOptions.RoleTypes.Tracker)
                    {
                        var tr = local.Data.Role.TryCast<TrackerRole>();
                        if (tr != null)
                        {
                            trackerReady = !inMeeting && !tr.IsCoolingDown && !tr.isTrackingActive;
                            if (tr.isTrackingActive && tr.currentTarget != null && tr.currentTarget.Data != null)
                            {
                                Vector2 tPos = tr.currentTarget.GetTruePosition();
                                trackedPlayerInfo = $"{ColorHelper.GetPlayerLabel(tr.currentTarget)} @ {Navigator.GetDetailedLocation(tPos)}";
                            }
                        }
                    }
                }
                catch { }
            }

            var state = new
            {
                customStrategy = Plugin.CustomStrategy?.Value ?? "",
                gameSettings,
                meetingInfo = inMeeting ? RoundMemory.CurrentMeetingInfo : "",
                diedThisRound = RoundMemory.GetDiedThisRoundSnapshot(),
                silentPlayers = inMeeting ? silentPlayers : new List<string>(),
                suspectBoard = RoundMemory.GetSuspectBoardSnapshot(),
                self = new
                {
                    name = local.Data?.PlayerName ?? "Unknown",
                    color = ColorHelper.GetPlayerColor(local),
                    role = roleName,
                    isImpostor,
                    isDead,
                    influencerReady,
                    influencerImages,
                    judgeCanOverrule,
                    detectiveReady,
                    trackerReady,
                    trackedPlayerInfo,
                    inVent = local.inVent,
                    inLobby = LobbyBehaviour.Instance != null,
                    inMeeting,
                    meetingSecondsElapsed = inMeeting ? MathF.Round(Time.time - RoundMemory.MeetingStartTime, 1) : 0f,
                    votingSecondsElapsed = MathF.Round(votingSecondsElapsed, 1),
                    playersAlreadyVoted,
                    secondsSinceRoundStart = MathF.Round(secondsSinceRoundStart, 1),
                    killsLikelyReady = !inMeeting && secondsSinceRoundStart >= MathF.Max(10f, killCdSetting - 2f),
                    aliveCount = allLiving.Count,
                    deadCount,
                    room = inMeeting ? RoundMemory.RoomBeforeMeeting : selfRoom,
                    mapSide = inMeeting ? RoundMemory.SideBeforeMeeting : Navigator.GetMapSide(selfPos),
                    myRecentPath = RoundMemory.GetMyRoomTrailSummary(),
                    camsActive,
                    nearCamera,
                    currentActivity,
                    killCooldown = MathF.Round(local.killTimer, 1),
                    canKill = isImpostor && !isDead && local.killTimer <= 0.1f,
                    partnerNearby,
                    doubleKillReady = isImpostor && !isDead && local.killTimer <= 0.1f && partnerNearby && nearbyCrewCount == 2,
                    hasVoted = RoundMemory.HasVotedThisMeeting,
                    impostorTeammates,
                    myVisualTasks
                },
                hardClearedCrewmates = RoundMemory.GetHardClearedSnapshot(),
                mapSideTracker = RoundMemory.GetMapSideTrackerSnapshot(Time.time),
                visiblePlayers = players,
                deadBodies,
                activeSabotages,
                tasks,
                nearbyVents,
                recentChat = RoundMemory.GetChatSnapshot(),
                witnessEvents = RoundMemory.GetEventsSnapshot(),
                meetingHistory = RoundMemory.GetMeetingHistorySnapshot()
            };

            return JsonSerializer.Serialize(state);
        }

        public static bool IsVisualTask(TaskTypes taskType)
        {
            return taskType == TaskTypes.SubmitScan ||
                   taskType == TaskTypes.ClearAsteroids ||
                   taskType == TaskTypes.EmptyGarbage ||
                   taskType == TaskTypes.PrimeShields;
        }

        public static bool IsSabotageTask(TaskTypes taskType)
        {
            return taskType == TaskTypes.FixLights ||
                   taskType == TaskTypes.ResetReactor ||
                   taskType == TaskTypes.ResetSeismic ||
                   taskType == TaskTypes.RestoreOxy ||
                   taskType == TaskTypes.FixComms ||
                   taskType == TaskTypes.StopCharles;
        }
    }
}
