using System;
using System.Collections.Generic;
using UnityEngine;

namespace AmongUsLLMBot
{
    public static class Navigator
    {
        private const float CellSize = 0.40f;
        // 0.21f radius => 0.42f diameter > 0.40f CellSize: adjacent walkable circles physically overlap
        // so thin EdgeCollider2D walls can NEVER slip between cardinal cells, without needing CircleCast per edge!
        private const float ClearanceRadius = 0.21f;
        private const int MaxAStarNodes = 10000;

        // Check ALL layers (~0) and filter out triggers, UI, players, and open doors
        // so EVERY solid prop (tables, boxes, engines, consoles, chairs, walls) is avoided!
        private const int WallMask = ~0;

        private static readonly Dictionary<long, bool> WalkableCache = new Dictionary<long, bool>();
        private static Ladder[] _cachedLadders;
        private static DeconControl[] _cachedDecons;
        private static bool _interactablesCached;
        private static float _lastInteractHelperTime;

        private static readonly Queue<Vector2> Waypoints = new Queue<Vector2>();
        private static Vector2 _finalTarget;
        private static bool _hasPath;

        private static Vector2 _lastCheckPos;
        private static float _stuckTimer;
        private static float _slideTimer;
        private static Vector2 _slideDir;
        private static int _replanFailures;

        public static Vector2 CurrentMoveDir { get; private set; } = Vector2.zero;
        public static bool HasActiveVelocity => CurrentMoveDir.sqrMagnitude > 0.01f;
        public static bool IsUnreachable => _replanFailures >= 4;

        public static void ClearMapCache()
        {
            WalkableCache.Clear();
            _cachedLadders = null;
            _cachedDecons = null;
            _interactablesCached = false;
            ResetStuck();
        }

        private static bool IsBlockingCollider(Collider2D col, bool ignoreDoors = false)
        {
            if (col == null || !col.enabled || col.isTrigger) return false;
            if (col.gameObject == null || !col.gameObject.activeInHierarchy) return false;

            int layer = col.gameObject.layer;
            // Ignore UI (5), Players (8), Ghost (12), Shadow (10)
            if (layer == 5 || layer == 8 || layer == 10) return false;

            // Ignore player, dead body, and console interactable colliders
            if (col.GetComponentInParent<PlayerControl>() != null) return false;
            if (col.GetComponentInParent<DeadBody>() != null) return false;
            if (col.GetComponentInParent<Console>() != null) return false;

            // Never treat an open door as a wall; optionally ignore all doors for static cache
            var door = col.GetComponentInParent<OpenableDoor>();
            if (door != null)
            {
                if (ignoreDoors || door.IsOpen) return false;
            }

            return true;
        }

        public static bool HasLineOfSight(Vector2 a, Vector2 b)
        {
            Vector2 delta = b - a;
            float dist = delta.magnitude;
            if (dist < 0.2f) return true;
            // Check BOTH ShadowMask (layer 10 vision blockers) and ShipOnlyMask (solid ship walls) — do NOT filter out layer 10!
            int losMask = Constants.ShadowMask | Constants.ShipOnlyMask;
            var hits = Physics2D.RaycastAll(a, delta.normalized, dist, losMask);
            if (hits == null) return true;
            foreach (var h in hits)
            {
                var col = h.collider;
                if (col == null || !col.enabled || col.isTrigger) continue;
                var door = col.GetComponentInParent<OpenableDoor>();
                if (door != null && door.IsOpen) continue;
                return false;
            }
            return true;
        }

        public static string GetRoomName(Vector2 position)
        {
            if (ShipStatus.Instance == null || ShipStatus.Instance.AllRooms == null)
                return LobbyBehaviour.Instance != null ? "Lobby" : "Hallway";

            foreach (var room in ShipStatus.Instance.AllRooms)
            {
                if (room != null && room.roomArea != null && room.roomArea.OverlapPoint(position))
                    return room.RoomId.ToString();
            }
            return "Hallway";
        }

        /// <summary>
        /// Pinpoints exact room + sub-room landmark (e.g. "Cafeteria (by emergency table)", "MedBay (at SubmitScan)", "Electrical (near vent)", or "Hallway near Electrical").
        /// </summary>
        public static string GetDetailedLocation(Vector2 position)
        {
            string room = GetRoomName(position);
            if (ShipStatus.Instance == null)
                return room;

            if (room == "Hallway" && ShipStatus.Instance.AllRooms != null)
            {
                string nearest1 = null;
                float d1 = float.MaxValue;
                foreach (var r in ShipStatus.Instance.AllRooms)
                {
                    if (r == null || r.RoomId == SystemTypes.Hallway) continue;
                    Vector2 rc = r.roomArea != null ? (Vector2)r.roomArea.bounds.center : (Vector2)r.transform.position;
                    float d = Vector2.Distance(position, rc);
                    if (d < d1)
                    {
                        d1 = d;
                        nearest1 = r.RoomId.ToString();
                    }
                }
                return nearest1 != null ? $"Hallway near {nearest1}" : "Hallway";
            }

            string landmark = FindNearestLandmark(position, room);
            return !string.IsNullOrEmpty(landmark) ? $"{room} ({landmark})" : room;
        }

        private static string FindNearestLandmark(Vector2 position, string room)
        {
            try
            {
                var ship = ShipStatus.Instance;
                if (ship == null) return "";

                // 1. Emergency table / button (e.g. Cafeteria table)
                if (ship.EmergencyButton != null)
                {
                    float ebDist = Vector2.Distance(position, ship.EmergencyButton.transform.position);
                    if (ebDist <= 2.8f)
                        return ebDist <= 1.4f ? "at emergency button" : "by cafe/emergency table";
                }

                // 2. Right next to a vent
                if (ship.AllVents != null)
                {
                    foreach (var v in ship.AllVents)
                    {
                        if (v == null) continue;
                        if (Vector2.Distance(position, v.transform.position) <= 1.35f)
                            return "by vent";
                    }
                }

                // 3. Nearest task/system console (MedScan, Lights, Wires, Trash, SwipeCard, etc.)
                if (ship.AllConsoles != null)
                {
                    string bestTask = null;
                    float bestDist = 1.65f;
                    foreach (var c in ship.AllConsoles)
                    {
                        if (c == null || c.TaskTypes == null || c.TaskTypes.Length == 0) continue;
                        float d = Vector2.Distance(position, c.transform.position);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            bestTask = c.TaskTypes[0].ToString();
                        }
                    }
                    if (!string.IsNullOrEmpty(bestTask))
                        return $"at {bestTask}";
                }

                // 4. Fallback: sub-room position relative to room center (center / top / bottom / left / right)
                if (ship.AllRooms != null)
                {
                    foreach (var r in ship.AllRooms)
                    {
                        if (r == null || r.roomArea == null || !r.RoomId.ToString().Equals(room, StringComparison.OrdinalIgnoreCase)) continue;
                        var b = r.roomArea.bounds;
                        Vector2 c = b.center;
                        float dx = position.x - c.x;
                        float dy = position.y - c.y;
                        if (MathF.Abs(dx) < b.extents.x * 0.35f && MathF.Abs(dy) < b.extents.y * 0.35f)
                            return "center";
                        string vPart = MathF.Abs(dy) >= b.extents.y * 0.35f ? (dy > 0 ? "top" : "bottom") : "";
                        string hPart = MathF.Abs(dx) >= b.extents.x * 0.35f ? (dx > 0 ? "right" : "left") : "";
                        if (!string.IsNullOrEmpty(vPart) && !string.IsNullOrEmpty(hPart)) return $"{vPart}-{hPart}";
                        return !string.IsNullOrEmpty(vPart) ? vPart : hPart;
                    }
                }
            }
            catch { }
            return "";
        }

        /// <summary>
        /// Estimates which room a moving player is heading toward based on their current velocity.
        /// </summary>
        public static string GetHeadingSummary(Vector2 position, Vector2 velocity)
        {
            if (velocity.sqrMagnitude < 0.25f) return "standing still";
            if (ShipStatus.Instance == null || ShipStatus.Instance.AllRooms == null)
                return "moving";

            Vector2 dir = velocity.normalized;
            string bestRoom = null;
            float bestScore = float.MaxValue;
            string currentRoom = GetRoomName(position);

            foreach (var r in ShipStatus.Instance.AllRooms)
            {
                if (r == null || r.RoomId == SystemTypes.Hallway) continue;
                string rName = r.RoomId.ToString();
                if (rName == currentRoom) continue;
                Vector2 rc = r.roomArea != null ? (Vector2)r.roomArea.bounds.center : (Vector2)r.transform.position;
                Vector2 toRoom = rc - position;
                float dist = toRoom.magnitude;
                if (dist < 1f || dist > 18f) continue;
                float dot = Vector2.Dot(dir, toRoom / dist);
                if (dot > 0.65f)
                {
                    float score = dist / dot;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestRoom = rName;
                    }
                }
            }
            if (bestRoom != null)
                return $"heading toward {bestRoom}";

            string compass = MathF.Abs(dir.x) > MathF.Abs(dir.y)
                ? (dir.x > 0 ? "Right" : "Left")
                : (dir.y > 0 ? "Up" : "Down");
            return $"moving {compass}";
        }

        /// <summary>
        /// Classifies any position as Left, Center, or Right side of the current map using the ship's room bounds.
        /// </summary>
        public static string GetMapSide(Vector2 position)
        {
            if (ShipStatus.Instance == null || ShipStatus.Instance.AllRooms == null || ShipStatus.Instance.AllRooms.Length == 0)
                return "Center";

            float minX = float.MaxValue, maxX = float.MinValue;
            foreach (var r in ShipStatus.Instance.AllRooms)
            {
                if (r == null) continue;
                float rx = r.roomArea != null ? r.roomArea.bounds.center.x : r.transform.position.x;
                if (rx < minX) minX = rx;
                if (rx > maxX) maxX = rx;
            }
            if (maxX <= minX + 1f) return "Center";

            float norm = (position.x - minX) / (maxX - minX);
            if (norm < 0.36f) return "Left";
            if (norm > 0.64f) return "Right";
            return "Center";
        }

        /// <summary>
        /// Finds the real Console in ShipStatus.AllConsoles for a sabotage or task (much more accurate than task.Locations[0]).
        /// </summary>
        public static bool TryFindTaskConsole(PlayerTask task, Vector2 selfPos, out Vector2 pos, out string roomName, out Console foundConsole)
        {
            pos = Vector2.zero;
            roomName = "Unknown";
            foundConsole = null;
            if (task == null) return false;

            if (ShipStatus.Instance != null && ShipStatus.Instance.AllConsoles != null)
            {
                float bestDist = float.MaxValue;
                foreach (var c in ShipStatus.Instance.AllConsoles)
                {
                    if (c == null || c.TaskTypes == null) continue;
                    bool matches = false;
                    for (int i = 0; i < c.TaskTypes.Length; i++)
                    {
                        if (c.TaskTypes[i] == task.TaskType)
                        {
                            matches = true;
                            break;
                        }
                    }
                    if (!matches) continue;

                    // For NormalPlayerTask, also verify ValidConsole if applicable
                    if (!GameStateCollector.IsSabotageTask(task.TaskType) && !task.ValidConsole(c))
                        continue;

                    Vector2 cPos = c.transform.position;
                    float d = Vector2.Distance(selfPos, cPos);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        foundConsole = c;
                        pos = cPos;
                        roomName = c.Room != SystemTypes.Hallway ? c.Room.ToString() : GetRoomName(cPos);
                    }
                }
            }

            if (foundConsole != null)
                return true;

            if (task.HasLocation && task.Locations != null && task.Locations.Count > 0)
            {
                pos = task.Locations[0];
                roomName = GetRoomName(pos);
                return true;
            }

            return false;
        }

        public static Vector2? FindRoomCenter(string roomName)
        {
            if (string.IsNullOrWhiteSpace(roomName) || ShipStatus.Instance == null || ShipStatus.Instance.AllRooms == null)
                return null;

            foreach (var room in ShipStatus.Instance.AllRooms)
            {
                if (room == null) continue;
                if (room.RoomId.ToString().Equals(roomName.Trim(), StringComparison.OrdinalIgnoreCase) ||
                    room.RoomId.ToString().Contains(roomName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (room.roomArea != null)
                        return room.roomArea.bounds.center;
                    return room.transform.position;
                }
            }
            return null;
        }

        public static Vector2? FindFleeRoom(Vector2 fromPos)
        {
            if (ShipStatus.Instance == null || ShipStatus.Instance.AllRooms == null) return null;
            Vector2? best = null;
            float bestDist = 10f;
            foreach (var room in ShipStatus.Instance.AllRooms)
            {
                if (room == null) continue;
                Vector2 c = room.roomArea != null ? (Vector2)room.roomArea.bounds.center : (Vector2)room.transform.position;
                float d = Vector2.Distance(fromPos, c);
                if (d > bestDist && d < 26f)
                {
                    bestDist = d;
                    best = c;
                }
            }
            return best;
        }

        public static void ResetStuck()
        {
            _stuckTimer = 0f;
            _slideTimer = 0f;
            _replanFailures = 0;
            Waypoints.Clear();
            _hasPath = false;
            CurrentMoveDir = Vector2.zero;
        }

        private static long Pack(int gx, int gy) => ((long)gx << 32) | (uint)gy;

        private static (int gx, int gy) WorldToGrid(Vector2 pos) =>
            (Mathf.RoundToInt(pos.x / CellSize), Mathf.RoundToInt(pos.y / CellSize));

        private static Vector2 GridToWorld(int gx, int gy) =>
            new Vector2(gx * CellSize, gy * CellSize);

        private static bool IsSolidWallAt(Vector2 worldPos, float radius, bool ignoreDoors = false)
        {
            var cols = Physics2D.OverlapCircleAll(worldPos, radius, WallMask);
            if (cols == null) return false;
            foreach (var c in cols)
            {
                if (IsBlockingCollider(c, ignoreDoors))
                    return true;
            }
            return false;
        }

        private static bool IsWalkable(int gx, int gy)
        {
            long key = Pack(gx, gy);
            if (WalkableCache.TryGetValue(key, out bool cached))
                return cached;

            bool free = !IsSolidWallAt(GridToWorld(gx, gy), ClearanceRadius);
            WalkableCache[key] = free;
            return free;
        }

        /// <summary>
        /// Checks that moving from point A to point B does NOT cross any thin EdgeCollider2D wall or ShortObject!
        /// </summary>
        private static bool HasClearCorridor(Vector2 a, Vector2 b, float radius = ClearanceRadius)
        {
            Vector2 delta = b - a;
            float dist = delta.magnitude;
            if (dist < 0.04f) return true;
            var hits = Physics2D.CircleCastAll(a, radius, delta.normalized, dist, WallMask);
            if (hits == null) return true;
            foreach (var h in hits)
            {
                if (IsBlockingCollider(h.collider))
                    return false;
            }
            return true;
        }

        private static (int gx, int gy) FindNearestWalkable(Vector2 pos)
        {
            var (cx, cy) = WorldToGrid(pos);
            if (IsWalkable(cx, cy)) return (cx, cy);

            (int gx, int gy) best = (cx, cy);
            float bestDist = float.MaxValue;

            for (int r = 1; r <= 7; r++)
            {
                bool foundInRing = false;
                for (int dx = -r; dx <= r; dx++)
                {
                    for (int dy = -r; dy <= r; dy++)
                    {
                        if (Math.Abs(dx) != r && Math.Abs(dy) != r) continue;
                        if (IsWalkable(cx + dx, cy + dy))
                        {
                            float d = Vector2.Distance(pos, GridToWorld(cx + dx, cy + dy));
                            if (d < bestDist)
                            {
                                bestDist = d;
                                best = (cx + dx, cy + dy);
                                foundInRing = true;
                            }
                        }
                    }
                }
                if (foundInRing) return best;
            }
            return best;
        }

        public static void SetDestination(Vector2 startFeetPos, Vector2 destination, bool isGhost)
        {
            Waypoints.Clear();
            _finalTarget = destination;
            _hasPath = true;
            _stuckTimer = 0f;

            if (isGhost)
            {
                Waypoints.Enqueue(destination);
                return;
            }

            var goalCell = FindNearestWalkable(destination);
            Vector2 safeGoal = GridToWorld(goalCell.gx, goalCell.gy);

            if (HasClearCorridor(startFeetPos, safeGoal))
            {
                Waypoints.Enqueue(safeGoal);
                return;
            }

            var startCell = FindNearestWalkable(startFeetPos);

            var open = new PriorityQueue<(int x, int y), float>();
            var gScore = new Dictionary<long, float>();
            var cameFrom = new Dictionary<long, (int x, int y)>();
            var closed = new HashSet<long>();

            long startKey = Pack(startCell.gx, startCell.gy);
            long goalKey = Pack(goalCell.gx, goalCell.gy);

            gScore[startKey] = 0f;
            open.Enqueue(startCell, Heuristic(startCell.gx, startCell.gy, goalCell.gx, goalCell.gy));

            int[] dx = { 1, -1, 0, 0, 1, 1, -1, -1 };
            int[] dy = { 0, 0, 1, -1, 1, -1, 1, -1 };
            float[] cost = { 1f, 1f, 1f, 1f, 1.414f, 1.414f, 1.414f, 1.414f };

            (int x, int y) bestReached = startCell;
            float bestH = float.MaxValue;
            bool reachedGoal = false;
            int expanded = 0;

            while (open.Count > 0 && expanded < MaxAStarNodes)
            {
                var cur = open.Dequeue();
                long curKey = Pack(cur.x, cur.y);
                if (!closed.Add(curKey)) continue;
                expanded++;

                Vector2 curWorld = GridToWorld(cur.x, cur.y);
                float distToDest = Vector2.Distance(curWorld, destination);
                if (distToDest < bestH) { bestH = distToDest; bestReached = cur; }

                // Stop as soon as we reach ANY walkable cell inside the ship within 1.35 units of the console/destination!
                // (High wall-mounted consoles like FixWiring and DivertPower sit 1.0–1.35 units above the walkable floor.)
                if (curKey == goalKey || distToDest <= 1.35f)
                {
                    bestReached = cur;
                    reachedGoal = true;
                    break;
                }

                float curG = gScore[curKey];

                for (int i = 0; i < 8; i++)
                {
                    int nx = cur.x + dx[i];
                    int ny = cur.y + dy[i];
                    long nKey = Pack(nx, ny);
                    if (closed.Contains(nKey)) continue;

                    if (nKey != goalKey && !IsWalkable(nx, ny)) continue;

                    // Prevent diagonal corner cutting (fast cached check — 0 CircleCasts inside A* loop!)
                    if (i >= 4 && (!IsWalkable(cur.x + dx[i], cur.y) || !IsWalkable(cur.x, cur.y + dy[i])))
                        continue;

                    float nextG = curG + cost[i];
                    if (!gScore.TryGetValue(nKey, out float existingG) || nextG < existingG)
                    {
                        gScore[nKey] = nextG;
                        cameFrom[nKey] = cur;
                        open.Enqueue((nx, ny), nextG + Heuristic(nx, ny, goalCell.gx, goalCell.gy));
                    }
                }
            }

            // If trapped in a tight 1-cell pocket next to furniture (e.g. Weapons chair), step out toward nearest open cell
            if (!reachedGoal && expanded <= 4)
            {
                Vector2 dir = (destination - startFeetPos).normalized;
                for (int angle = 0; angle < 360; angle += 45)
                {
                    float rad = angle * Mathf.Deg2Rad;
                    Vector2 testDir = new Vector2(dir.x * MathF.Cos(rad) - dir.y * MathF.Sin(rad),
                                                  dir.x * MathF.Sin(rad) + dir.y * MathF.Cos(rad));
                    Vector2 probe = startFeetPos + testDir * 0.9f;
                    if (!IsSolidWallAt(probe, 0.14f))
                    {
                        Waypoints.Enqueue(probe);
                        Plugin.Logger?.LogInfo($"[Bot Nav] Escaping tight pocket ({expanded} nodes) -> {GetRoomName(destination)}");
                        return;
                    }
                }
            }

            var rawPath = new List<Vector2>();
            var node = bestReached;
            while (true)
            {
                rawPath.Add(GridToWorld(node.x, node.y));
                long k = Pack(node.x, node.y);
                if (!cameFrom.TryGetValue(k, out var prev)) break;
                node = prev;
            }
            rawPath.Reverse();

            var smoothed = SmoothPath(startFeetPos, rawPath);
            foreach (var pt in smoothed)
                Waypoints.Enqueue(pt);

            Plugin.Logger?.LogInfo($"[Bot Nav] Planned {smoothed.Count} waypoints ({expanded} nodes, reached={reachedGoal}) -> {GetRoomName(destination)}");
        }

        private static float Heuristic(int x1, int y1, int x2, int y2)
        {
            int dx = Math.Abs(x1 - x2);
            int dy = Math.Abs(y1 - y2);
            return Math.Max(dx, dy) + 0.414f * Math.Min(dx, dy);
        }

        private static List<Vector2> SmoothPath(Vector2 start, List<Vector2> raw)
        {
            var result = new List<Vector2>();
            if (raw.Count == 0) return result;

            Vector2 anchor = start;
            int idx = 0;
            while (idx < raw.Count)
            {
                int furthest = idx;
                for (int j = Math.Min(raw.Count - 1, idx + 12); j > idx; j--)
                {
                    if (HasClearCorridor(anchor, raw[j], ClearanceRadius))
                    {
                        furthest = j;
                        break;
                    }
                }
                result.Add(raw[furthest]);
                anchor = raw[furthest];
                idx = furthest + 1;
            }
            return result;
        }

        public static bool MoveToward(PlayerControl local, Vector2 target, float stopDistance = 1.45f)
        {
            if (local == null || local.MyPhysics == null)
                return false;

            Vector2 feetPos = local.GetTruePosition();
            bool isGhost = local.Data != null && local.Data.IsDead;

            if (Vector2.Distance(feetPos, target) <= stopDistance)
            {
                ResetStuck();
                return true;
            }

            if (!_hasPath || Vector2.Distance(_finalTarget, target) > 1.2f)
            {
                SetDestination(feetPos, target, isGhost);
            }

            while (Waypoints.Count > 1 && Vector2.Distance(feetPos, Waypoints.Peek()) < 0.45f)
            {
                Waypoints.Dequeue();
            }

            Vector2 stepTarget = Waypoints.Count > 0 ? Waypoints.Peek() : target;
            Vector2 toTarget = stepTarget - feetPos;

            // If we reached the nearest walkable cell right beside a wall-mounted console, treat as arrived if <= 1.5f
            if (Waypoints.Count <= 1 && toTarget.magnitude < 0.35f)
            {
                if (Vector2.Distance(feetPos, target) <= MathF.Max(stopDistance, 1.55f))
                {
                    ResetStuck();
                    return true;
                }
                toTarget = target - feetPos;
            }

            Vector2 desiredDir = toTarget.normalized;

            if (!isGhost)
            {
                if (_slideTimer > 0f)
                {
                    _slideTimer -= Time.deltaTime;
                    CurrentMoveDir = _slideDir;
                    return false;
                }

                // Auto-use nearby Ladder (Airship/Fungle) or DeconControl (MIRA/Polus) if it brings us closer to target
                if (Time.time - _lastInteractHelperTime > 2.0f)
                {
                    TryUseNearbyLadderOrDecon(feetPos, target);
                }

                if (Vector2.Distance(feetPos, _lastCheckPos) < 0.05f)
                {
                    _stuckTimer += Time.deltaTime;
                    if (_stuckTimer > 0.7f)
                    {
                        _replanFailures++;
                        _stuckTimer = 0f;
                        WalkableCache.Clear();

                        var hit = FindFirstSolidHit(feetPos, desiredDir, 0.55f);
                        if (hit.HasValue)
                        {
                            Vector2 n = hit.Value.normal;
                            Vector2 tA = new Vector2(-n.y, n.x);
                            Vector2 tB = new Vector2(n.y, -n.x);
                            _slideDir = ((Vector2.Dot(tA, desiredDir) >= Vector2.Dot(tB, desiredDir) ? tA : tB) + n * 0.35f).normalized;
                            _slideTimer = 0.35f;
                        }

                        SetDestination(feetPos, target, false);
                    }
                }
                else
                {
                    _stuckTimer = 0f;
                    _replanFailures = 0;
                    _lastCheckPos = feetPos;
                }

                desiredDir = SmoothWallSlide(feetPos, desiredDir);
            }

            CurrentMoveDir = desiredDir;
            return false;
        }

        private static void TryUseNearbyLadderOrDecon(Vector2 feetPos, Vector2 target)
        {
            try
            {
                if (!_interactablesCached)
                {
                    _interactablesCached = true;
                    _cachedLadders = UnityEngine.Object.FindObjectsOfType<Ladder>();
                    _cachedDecons = UnityEngine.Object.FindObjectsOfType<DeconControl>();
                }

                float curDist = Vector2.Distance(feetPos, target);
                if (_cachedLadders != null)
                {
                    foreach (var l in _cachedLadders)
                    {
                        if (l == null || l.Destination == null || l.IsCoolingDown()) continue;
                        if (Vector2.Distance(feetPos, l.transform.position) <= 1.35f)
                        {
                            float destDist = Vector2.Distance(l.Destination.transform.position, target);
                            if (destDist + 2.5f < curDist)
                            {
                                _lastInteractHelperTime = Time.time;
                                l.Use();
                                _hasPath = false;
                                return;
                            }
                        }
                    }
                }

                if (_stuckTimer > 0.35f && _cachedDecons != null)
                {
                    foreach (var d in _cachedDecons)
                    {
                        if (d == null) continue;
                        if (Vector2.Distance(feetPos, d.transform.position) <= 1.75f)
                        {
                            _lastInteractHelperTime = Time.time;
                            d.Use();
                            return;
                        }
                    }
                }
            }
            catch { }
        }

        private static RaycastHit2D? FindFirstSolidHit(Vector2 feetPos, Vector2 dir, float dist)
        {
            var hits = Physics2D.CircleCastAll(feetPos, 0.22f, dir, dist, WallMask);
            if (hits == null) return null;
            foreach (var h in hits)
            {
                if (IsBlockingCollider(h.collider))
                    return h;
            }
            return null;
        }

        private static Vector2 SmoothWallSlide(Vector2 feetPos, Vector2 dir)
        {
            var hit = FindFirstSolidHit(feetPos, dir, 0.42f);
            if (!hit.HasValue) return dir;

            Vector2 n = hit.Value.normal;
            Vector2 tangent = dir - Vector2.Dot(dir, n) * n;
            if (tangent.sqrMagnitude > 0.05f)
                return (tangent.normalized + n * 0.18f).normalized;

            return dir;
        }
    }
}
