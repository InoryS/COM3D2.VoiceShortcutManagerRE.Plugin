using System;
using System.Collections.Generic;

namespace COM3D2.VoiceShortcutManagerRE.Plugin.ShapeKeys
{
    public enum ShapeKeyOverrideMode
    {
        Static,
        Animating
    }

    /// <summary>
    /// ShapeKey animation curve modes, modeled after COM3D2.ShapeAnimator.Plugin's AnimeType.
    /// </summary>
    public enum ShapeKeyAnimMode
    {
        /// <summary>Ping-pong: min → max → min (original behavior).</summary>
        PingPong = 0,
        /// <summary>Continuously rise from min to max, then wrap back to min.</summary>
        Increase = 1,
        /// <summary>Continuously fall from max to min, then wrap back to max.</summary>
        Decrease = 2,
        /// <summary>Jump to a new random value within [min, max] at a fixed speed interval.</summary>
        Random = 3,
        /// <summary>Slow-fast-slow: cubic SmoothStep ping-pong between min and max.</summary>
        SlowFastSlow = 4,
        /// <summary>Fast-slow-fast: linear plus cosine-correction ping-pong between min and max.</summary>
        FastSlowFast = 5,
        /// <summary>Ease-out: cubic deceleration ping-pong between min and max.</summary>
        EaseOut = 6,
        /// <summary>Ease-in: cubic acceleration ping-pong between min and max.</summary>
        EaseIn = 7,
        /// <summary>Spring: under-damped spring response with overshoot bounce between min and max.</summary>
        Spring = 8
    }

    public enum ShapeKeyStopBehavior
    {
        HoldCurrent,
        ResetToZero,
        ReleaseToGame
    }

    public enum ShapeKeyTargetScope
    {
        ActiveVisibleMaids,
        AllLoadedMaids,
        SpecificMaid
    }

    public sealed class ShapeKeyOverride
    {
        public string KeyName { get; set; }
        public string SlotFilter { get; set; }
        public ShapeKeyTargetScope TargetScope { get; set; }
        public string TargetMaidGuid { get; set; }

        public ShapeKeyOverrideMode Mode { get; set; }
        public ShapeKeyAnimMode AnimMode { get; set; }
        public bool IsActive { get; set; }
        public bool IsPaused { get; set; }

        public float CurrentValue { get; set; }
        public float MinValue { get; set; }
        public float MaxValue { get; set; }
        public float Speed { get; set; }
        public bool Increasing { get; set; }

        /// <summary>Countdown (seconds) until the next random jump. Only used by Random mode.</summary>
        public float RandomCountdown { get; set; }

        /// <summary>
        ///     One-way normalized progress [0, 1] for the easing-curve and spring modes.
        ///     Advanced by Speed every tick; direction is tracked by <see cref="Increasing"/>.
        /// </summary>
        public float Phase { get; set; }

        public ShapeKeyStopBehavior StopBehavior { get; set; }

        // Internal runtime tracking for zero-GC animation ticks and render flushing.
        internal bool IsPreview;
        internal bool IsStandardFaceKey;
        internal float LastAppliedFaceValue = float.NaN;
        internal float LastAppliedBodyValue = float.NaN;

        public ShapeKeyOverride Clone()
        {
            return new ShapeKeyOverride
            {
                KeyName = KeyName,
                SlotFilter = SlotFilter,
                TargetScope = TargetScope,
                TargetMaidGuid = TargetMaidGuid,
                Mode = Mode,
                AnimMode = AnimMode,
                IsActive = IsActive,
                IsPaused = IsPaused,
                CurrentValue = CurrentValue,
                MinValue = MinValue,
                MaxValue = MaxValue,
                Speed = Speed,
                Increasing = Increasing,
                RandomCountdown = RandomCountdown,
                Phase = Phase,
                StopBehavior = StopBehavior
            };
        }
    }

    public sealed class DiscoveredShapeKeyInfo
    {
        public string KeyName { get; set; }
        public string Category { get; set; }
        public string SlotIdName { get; set; }
        public float CurrentValue { get; set; }
        public bool IsFace { get; set; }
        public bool IsBlacklisted { get; set; }
        public bool IsOverridden { get; set; }
    }

    internal static class ShapeKeyCompat
    {
        private static readonly HashSet<string> StandardFaceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "eyeclose",
            "eyeclose2",
            "eyeclose3",
            "eyeclose5",
            "eyeclose6",
            "eyeclose7",
            "eyeclose8",
            "eyeclose1_normal",
            "eyeclose1_tare",
            "eyeclose1_tsuri",
            "eyeclose2_normal",
            "eyeclose2_tare",
            "eyeclose2_tsuri",
            "eyeclose5_normal",
            "eyeclose5_tare",
            "eyeclose5_tsuri",
            "eyeclose6_normal",
            "eyeclose6_tare",
            "eyeclose6_tsuri",
            "eyeclose7_normal",
            "eyeclose7_tare",
            "eyeclose7_tsuri",
            "eyeclose8_normal",
            "eyeclose8_tare",
            "eyeclose8_tsuri",
            "eyebig",
            "hitomih",
            "hitomis",
            "hoho",
            "hoho2",
            "hohol",
            "hohos",
            "mayuha",
            "mayuup",
            "mayuv",
            "mayuvhalf",
            "mayuw",
            "moutha",
            "mouthc",
            "mouthdw",
            "mouthfera",
            "mouthferar",
            "mouthhe",
            "mouthi",
            "mouths",
            "mouthup",
            "mouthuphalf",
            "namida",
            "nosefook",
            "shock",
            "tangopen",
            "tangout",
            "tangup",
            "tear1",
            "tear2",
            "tear3",
            "toothoff",
            "uru-uru",
            "yodare"
        };

        public static bool IsNullOrWhiteSpace(string value)
        {
            if (value == null)
                return true;

            for (int i = 0; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i]))
                    return false;
            }

            return true;
        }

        public static bool EqualsOrdinalIgnoreCase(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        public static string NormalizeKey(string keyName)
        {
            if (IsNullOrWhiteSpace(keyName))
                return null;

            return keyName.Trim();
        }

        public static string NormalizeSlotFilter(string slotFilter)
        {
            if (IsNullOrWhiteSpace(slotFilter))
                return null;

            return slotFilter.Trim();
        }

        public static bool IsStandardFaceKey(string keyName)
        {
            if (IsNullOrWhiteSpace(keyName))
                return false;

            if (StandardFaceKeys.Contains(keyName))
                return true;

            return keyName.StartsWith("eyeclose", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("mouth", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("mayu", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("hoho", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("hitomi", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("tear", StringComparison.OrdinalIgnoreCase)
                || keyName.StartsWith("tang", StringComparison.OrdinalIgnoreCase);
        }
    }
}
