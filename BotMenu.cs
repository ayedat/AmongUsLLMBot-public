using System;
using UnityEngine;

namespace AmongUsLLMBot
{
    public class BotMenu : MonoBehaviour
    {
        public BotMenu(IntPtr ptr) : base(ptr) { }

        private bool _showMenu = true;
        private bool _showThoughts = true;
        private bool _showBrainLog = false;
        private int _thoughtOffsetFromLatest = 0; // 0 = latest thought
        private Rect _windowRect = new Rect(20, 20, 350, 640);
        private bool _dragging;
        private Vector2 _dragOffset;

        private void Update()
        {
            Plugin.TickFromBotMenu();

            if (Input.GetKeyDown(Plugin.MenuToggleKey.Value))
            {
                _showMenu = !_showMenu;
            }
        }

        private void OnGUI()
        {
            try
            {
                DrawMenu();
            }
            catch { }
        }

        private void DrawMenu()
        {
            if (!_showMenu)
            {
                if (GUI.Button(new Rect(12, 12, 225, 26), $"Claude Bot [{(Plugin.BotEnabled.Value ? "ON" : "OFF")}] ({Plugin.MenuToggleKey.Value})"))
                    _showMenu = true;
                return;
            }

            HandleDragging();

            float dynamicHeight = 630f + (_showThoughts ? 148f : 0f) + (_showBrainLog ? 138f : 0f);
            _windowRect.height = dynamicHeight;
            _windowRect.x = Mathf.Clamp(_windowRect.x, 4f, Mathf.Max(4f, Screen.width - _windowRect.width - 4f));
            _windowRect.y = Mathf.Clamp(_windowRect.y, 4f, Mathf.Max(4f, Screen.height - _windowRect.height - 4f));

            GUI.color = new Color(0.08f, 0.08f, 0.12f, 0.95f);
            GUI.Box(_windowRect, "");
            GUI.color = Color.white;

            float x = _windowRect.x + 12;
            float y = _windowRect.y + 8;
            float w = _windowRect.width - 24;

            // Header bar
            string pingStr = Plugin.Llm.LastLatencySeconds > 0.01 ? $" ({Plugin.Llm.LastLatencySeconds:F1}s)" : "";
            GUI.Label(new Rect(x, y, w - 55, 22), $"<b>Claude Bot v3.0</b>{pingStr}");
            if (GUI.Button(new Rect(x + w - 50, y, 50, 20), "Hide"))
                _showMenu = false;
            y += 24;

            // Live role + room + thinking indicator
            var local = PlayerControl.LocalPlayer;
            string roleStr = local?.Data?.Role != null ? local.Data.Role.Role.ToString() : "None";
            string roomStr = local != null ? Navigator.GetRoomName(local.transform.position) : "Menu";
            string stateLine = Plugin.BotEnabled.Value
                ? (Plugin.IsThinking ? $"ON (Thinking...) | {roleStr} @ {roomStr}" : $"ON | {roleStr} @ {roomStr}")
                : $"OFF | {roleStr} @ {roomStr}";
            GUI.Label(new Rect(x, y, w, 20), stateLine);
            y += 22;

            // Big enable/disable button
            GUI.backgroundColor = Plugin.BotEnabled.Value ? new Color(0.2f, 0.75f, 0.35f) : new Color(0.75f, 0.25f, 0.25f);
            if (GUI.Button(new Rect(x, y, w, 30), Plugin.BotEnabled.Value ? "Disable Bot (F8)" : "Enable Bot (F8)"))
                Plugin.ToggleBot();
            GUI.backgroundColor = Color.white;
            y += 36;

            // Model selector
            GUI.Label(new Rect(x, y, w, 18), $"Model: <b>{Plugin.ModelName.Value}</b>");
            y += 20;
            float thirdW = (w - 8) / 3f;
            DrawChoiceButton(new Rect(x, y, thirdW, 24), "haiku", Plugin.ModelName);
            DrawChoiceButton(new Rect(x + thirdW + 4, y, thirdW, 24), "sonnet", Plugin.ModelName);
            DrawChoiceButton(new Rect(x + (thirdW + 4) * 2, y, thirdW, 24), "opus", Plugin.ModelName);
            y += 29;

            // Personality selector
            GUI.Label(new Rect(x, y, w, 18), $"Personality: <b>{Plugin.Personality.Value}</b>");
            y += 20;
            float qW = (w - 9) / 4f;
            DrawChoiceButton(new Rect(x, y, qW, 22), "Detective", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3), y, qW, 22), "Chill", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3) * 2, y, qW, 22), "Aggressive", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3) * 3, y, qW, 22), "Sus", Plugin.Personality);
            y += 25;
            DrawChoiceButton(new Rect(x, y, qW, 22), "Paranoid", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3), y, qW, 22), "Jester", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3) * 2, y, qW, 22), "Bodyguard", Plugin.Personality);
            DrawChoiceButton(new Rect(x + (qW + 3) * 3, y, qW, 22), "Silent", Plugin.Personality);
            y += 25;
            float hW = (w - 4) / 2f;
            DrawChoiceButton(new Rect(x, y, hW, 22), "Leader", Plugin.Personality);
            DrawChoiceButton(new Rect(x + hW + 4, y, hW, 22), "Mastermind", Plugin.Personality);
            y += 28;

            // Interval controls
            GUI.Label(new Rect(x, y, w - 90, 22), $"Interval: {Plugin.DecisionInterval.Value:F1}s");
            if (GUI.Button(new Rect(x + w - 84, y, 40, 22), "-1s"))
                Plugin.DecisionInterval.Value = Mathf.Max(1.0f, Plugin.DecisionInterval.Value - 1.0f);
            if (GUI.Button(new Rect(x + w - 40, y, 40, 22), "+1s"))
                Plugin.DecisionInterval.Value = Mathf.Min(15.0f, Plugin.DecisionInterval.Value + 1.0f);
            y += 28;

            // Feature toggles
            float halfW = (w - 6) / 2f;
            DrawFeatureButton(new Rect(x, y, halfW, 25), "Chat", Plugin.AllowChat);
            DrawFeatureButton(new Rect(x + halfW + 6, y, halfW, 25), "Vote", Plugin.AllowVote);
            y += 29;

            DrawFeatureButton(new Rect(x, y, halfW, 25), "Move/Tasks", Plugin.AllowMove);
            DrawFeatureButton(new Rect(x + halfW + 6, y, halfW, 25), "Report", Plugin.AllowReport);
            y += 29;

            DrawFeatureButton(new Rect(x, y, halfW, 25), "Impostor", Plugin.AllowImpostorActions);
            DrawFeatureButton(new Rect(x + halfW + 6, y, halfW, 25), "Lobby Chat", Plugin.AllowLobbyChat);
            y += 29;

            DrawFeatureButton(new Rect(x, y, w, 24), "Smart Meetings (Sonnet)", Plugin.HybridMeetingSonnet);
            y += 30;

            // Live activity readout
            GUI.Label(new Rect(x, y, w, 18), $"<b>Now:</b> {Plugin.CurrentActivity}");
            y += 20;
            GUI.Box(new Rect(x, y, w, 34), "");
            GUI.Label(new Rect(x + 6, y + 4, w - 12, 26), Plugin.LastStatusMessage);
            y += 40;

            // Panels toggle row
            if (GUI.Button(new Rect(x, y, halfW, 24), _showThoughts ? "Hide Thoughts ▲" : "Show Thoughts ▼"))
                _showThoughts = !_showThoughts;
            if (GUI.Button(new Rect(x + halfW + 6, y, halfW, 24), _showBrainLog ? "Hide Events ▲" : "Show Events ▼"))
                _showBrainLog = !_showBrainLog;
            y += 28;

            if (_showThoughts)
            {
                var thoughts = RoundMemory.GetThoughtsSnapshot();
                int count = thoughts.Length;
                if (count == 0) _thoughtOffsetFromLatest = 0;
                else _thoughtOffsetFromLatest = Mathf.Clamp(_thoughtOffsetFromLatest, 0, count - 1);

                string header = count > 0
                    ? $"<b>Claude's Thought ({count - _thoughtOffsetFromLatest}/{count}):</b>"
                    : "<b>Claude's Full Thoughts:</b>";
                GUI.Label(new Rect(x, y, w - 92, 20), header);

                if (GUI.Button(new Rect(x + w - 88, y, 42, 20), "Prev") && count > 0)
                    _thoughtOffsetFromLatest = Mathf.Min(count - 1, _thoughtOffsetFromLatest + 1);
                if (GUI.Button(new Rect(x + w - 42, y, 42, 20), "Next") && count > 0)
                    _thoughtOffsetFromLatest = Mathf.Max(0, _thoughtOffsetFromLatest - 1);
                y += 22;

                string displayThought = count > 0
                    ? thoughts[count - 1 - _thoughtOffsetFromLatest]
                    : Plugin.LastFullThought;

                GUI.Box(new Rect(x, y, w, 120), "");
                GUI.Label(new Rect(x + 6, y + 5, w - 12, 110), displayThought);
                y += 126;
            }

            if (_showBrainLog)
            {
                var events = RoundMemory.GetEventsSnapshot();
                string logText = events.Length == 0
                    ? "No witness events yet..."
                    : string.Join("\n", events, Math.Max(0, events.Length - 6), Math.Min(6, events.Length));
                GUI.Box(new Rect(x, y, w, 132), "");
                GUI.Label(new Rect(x + 6, y + 4, w - 12, 124), logText);
                y += 138;
            }

            // Footer
            GUI.Label(new Rect(x, y, w, 20), $"Persistent Claude | Menu: {Plugin.MenuToggleKey.Value} | Bot: {Plugin.ToggleKey.Value}");
        }

        private static void DrawChoiceButton(Rect rect, string value, BepInEx.Configuration.ConfigEntry<string> entry)
        {
            bool selected = entry.Value.Equals(value, StringComparison.OrdinalIgnoreCase);
            GUI.backgroundColor = selected ? new Color(0.25f, 0.55f, 0.9f) : Color.white;
            if (GUI.Button(rect, value))
                entry.Value = value;
            GUI.backgroundColor = Color.white;
        }

        private static void DrawFeatureButton(Rect rect, string label, BepInEx.Configuration.ConfigEntry<bool> entry)
        {
            GUI.backgroundColor = entry.Value ? new Color(0.2f, 0.65f, 0.35f) : new Color(0.45f, 0.45f, 0.45f);
            if (GUI.Button(rect, $"{label}: {(entry.Value ? "ON" : "OFF")}"))
                entry.Value = !entry.Value;
            GUI.backgroundColor = Color.white;
        }

        private void HandleDragging()
        {
            Event e = Event.current;
            if (e == null) return;

            Rect dragBar = new Rect(_windowRect.x, _windowRect.y, _windowRect.width - 60, 28);
            if (e.type == EventType.MouseDown && dragBar.Contains(e.mousePosition))
            {
                _dragging = true;
                _dragOffset = e.mousePosition - new Vector2(_windowRect.x, _windowRect.y);
                e.Use();
            }
            else if (e.type == EventType.MouseUp)
            {
                _dragging = false;
            }
            else if (_dragging && e.type == EventType.MouseDrag)
            {
                _windowRect.x = e.mousePosition.x - _dragOffset.x;
                _windowRect.y = e.mousePosition.y - _dragOffset.y;
                e.Use();
            }
        }
    }
}
