using System;

namespace AmongUsLLMBot
{
    public static class ColorHelper
    {
        private static readonly string[] ColorNames =
        {
            "Red", "Blue", "Green", "Pink", "Orange", "Yellow",
            "Black", "White", "Purple", "Brown", "Cyan", "Lime",
            "Maroon", "Rose", "Banana", "Gray", "Tan", "Coral"
        };

        public static string GetColorName(int colorId)
        {
            if (colorId >= 0 && colorId < ColorNames.Length)
                return ColorNames[colorId];
            return $"Color{colorId}";
        }

        public static string GetPlayerColor(PlayerControl player)
        {
            if (player == null || player.Data == null) return "Unknown";
            return GetColorName(player.Data.DefaultOutfit?.ColorId ?? -1);
        }

        public static string GetPlayerLabel(PlayerControl player)
        {
            if (player == null || player.Data == null) return "Unknown";
            return $"{player.Data.PlayerName} ({GetPlayerColor(player)})";
        }

        public static PlayerControl FindPlayerByNameOrColor(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            query = query.Trim();

            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null) continue;
                if (p.Data.PlayerName.Equals(query, StringComparison.OrdinalIgnoreCase))
                    return p;
                if (GetPlayerColor(p).Equals(query, StringComparison.OrdinalIgnoreCase))
                    return p;
            }

            // Partial match fallback (e.g. "Red (Player1)")
            foreach (var p in PlayerControl.AllPlayerControls)
            {
                if (p == null || p.Data == null) continue;
                if (query.Contains(p.Data.PlayerName, StringComparison.OrdinalIgnoreCase) ||
                    query.Contains(GetPlayerColor(p), StringComparison.OrdinalIgnoreCase))
                    return p;
            }

            return null;
        }
    }
}
