using System;
using System.Collections.Generic;
using BepInEx.Bootstrap;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace COM3D2.VoiceShortcutManagerRE.Plugin.ShapeKeys
{
    /// <summary>
    /// ShapeKey override & animation manager modeled after COM3D2.ShapekeyMaster:
    /// values are applied inside the FixBlendValues / FixBlendValues_Face Harmony prefix by
    /// looking up morph.hash directly, with no pre-bound binding tables. Animation modes
    /// (PingPong / Increase / Decrease / Random / SlowFastSlow / FastSlowFast / EaseOut / EaseIn / Spring)
    /// follow COM3D2.ShapeAnimator.Plugin.
    /// </summary>
    public sealed class ShapeKeyManager : IDisposable
    {
        public const string ShapekeyMasterGuid = "org.krypto5863.com3d2.shapekeymaster";

        private const float MaxTickDeltaTime = 0.1f;
        private const float ChangeEpsilon = 0.0005f;

        private readonly ManualLogSource _logger;
        private readonly Func<List<Maid>> _targetMaidProvider;
        private readonly ShapeKeyRegistry _registry;
        private readonly ShapeKeyHarmonyPatches _patches;
        private readonly ShapeKeyDiscoveryService _discoveryService;

        // Active voice/UI overrides keyed by normalized key name (case-insensitive).
        private readonly Dictionary<string, ShapeKeyOverride> _overrides =
            new Dictionary<string, ShapeKeyOverride>(StringComparer.OrdinalIgnoreCase);

        // Flat list mirroring _overrides.
        private readonly List<ShapeKeyOverride> _overrideList = new List<ShapeKeyOverride>(16);

        // Separate live UI preview override so previewing and cancelling never clobbers an existing active override.
        private ShapeKeyOverride _previewOverride;

        // Original blend values captured before overriding: morph -> (blendIndex -> original value).
        // Used to restore values when an override is released.
        private readonly Dictionary<TMorph, Dictionary<int, float>> _originalValues =
            new Dictionary<TMorph, Dictionary<int, float>>();

        // Pre-allocated dirty flush queues.
        private readonly HashSet<TMorph> _dirtyFullSet = new HashSet<TMorph>();
        private readonly List<TMorph> _dirtyFullList = new List<TMorph>(16);
        private readonly HashSet<TMorph> _dirtyFaceSet = new HashSet<TMorph>();
        private readonly List<TMorph> _dirtyFaceList = new List<TMorph>(8);

        // Reusable scratch buffers.
        private readonly HashSet<Maid> _targetMaidScratch = new HashSet<Maid>();
        private readonly HashSet<Maid> _cachedTargetMaids = new HashSet<Maid>();
        private readonly List<TBodySkin> _skinQueryScratch = new List<TBodySkin>(64);
        private readonly List<TMorph> _morphScratch = new List<TMorph>(32);

        private float _bodyFlushTimer;
        private float _targetRefreshTimer;
        private bool _disposed;

        public float BodyAnimationUpdateInterval { get; set; }
        public bool ResetOverridesOnSceneChange { get; set; }
        public bool ShapekeyMasterDetected { get; private set; }
        public ShapeKeyBlacklist Blacklist { get; private set; }

        public ShapeKeyManager(ManualLogSource logger, string configDir, Func<List<Maid>> targetMaidProvider)
        {
            _logger = logger;
            _targetMaidProvider = targetMaidProvider;

            BodyAnimationUpdateInterval = 0.033f;
            ResetOverridesOnSceneChange = false;

            Blacklist = new ShapeKeyBlacklist(configDir, logger);
            _registry = new ShapeKeyRegistry(logger);
            _patches = new ShapeKeyHarmonyPatches(logger);
            _discoveryService = new ShapeKeyDiscoveryService(Blacklist, _targetMaidProvider, IsOverrideActive);

            DetectShapekeyMaster();
        }

        private void DetectShapekeyMaster()
        {
            try
            {
                if (Chainloader.PluginInfos != null && Chainloader.PluginInfos.ContainsKey(ShapekeyMasterGuid))
                {
                    ShapekeyMasterDetected = true;
                    if (_logger != null)
                    {
                        _logger.LogInfo(
                            "ShapekeyMaster detected — running in cooperative override mode " +
                            "(voice overrides take precedence while active and yield back when released).");
                    }
                }
            }
            catch
            {
                ShapekeyMasterDetected = false;
            }
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        public void ApplyHarmonyPatches(Harmony harmony)
        {
            if (_disposed)
                return;

            if (!ShapekeyMasterDetected)
                DetectShapekeyMaster();

            _patches.Apply(harmony, this);
        }

        public void RemoveHarmonyPatches()
        {
            _patches.Remove();
        }

        public void BootstrapExistingMorphs()
        {
            if (_disposed)
                return;

            _registry.BootstrapFromAllLoadedMaids();
            RefreshTargetMaidCache();

            if (_overrideList.Count > 0 || _previewOverride != null)
            {
                ReapplyAllOverridesAndFlush();
            }
        }

        public void OnSceneLoaded()
        {
            if (_disposed)
                return;

            ClearPreview();
            RefreshTargetMaidCache();

            if (ResetOverridesOnSceneChange)
            {
                ReleaseAllOverrides();
                _registry.PruneDestroyedMorphs();
                _registry.BootstrapFromAllLoadedMaids();
                return;
            }

            _registry.PruneDestroyedMorphs();
            _registry.BootstrapFromAllLoadedMaids();

            if (_overrideList.Count > 0)
            {
                ReapplyAllOverridesAndFlush();
            }
        }

        /// <summary>
        /// Central animation tick called from Plugin.Update().
        /// </summary>
        public void TickUpdate(float deltaTime)
        {
            if (_disposed)
                return;

            int overrideCount = _overrideList.Count;
            if (overrideCount == 0)
                return;

            float dt = Mathf.Clamp(deltaTime, 0f, MaxTickDeltaTime);
            if (dt <= 0f)
                return;

            _bodyFlushTimer += dt;
            _targetRefreshTimer += dt;
            if (_targetRefreshTimer >= 0.25f)
            {
                _targetRefreshTimer = 0f;
                RefreshTargetMaidCache();
            }

            float interval = BodyAnimationUpdateInterval;
            bool allowBodyFlush = interval <= 0f || _bodyFlushTimer >= interval;
            bool anyBodyNeedsFlush = false;

            for (int i = 0; i < overrideCount; i++)
            {
                ShapeKeyOverride ov = _overrideList[i];
                if (ov.Mode != ShapeKeyOverrideMode.Animating || !ov.IsActive || ov.IsPaused)
                    continue;

                AdvanceAnimation(ov, dt);

                bool faceChanged = float.IsNaN(ov.LastAppliedFaceValue)
                    || Mathf.Abs(ov.CurrentValue - ov.LastAppliedFaceValue) >= ChangeEpsilon;

                if (faceChanged)
                {
                    if (ov.IsStandardFaceKey)
                    {
                        // Standard face keys piggyback on the game's per-frame FixBlendValues_Face.
                        QueueFaceDirtyForOverride(ov);
                        ov.LastAppliedFaceValue = ov.CurrentValue;
                    }
                    else if (allowBodyFlush)
                    {
                        QueueFullDirtyForOverride(ov, ref anyBodyNeedsFlush);
                        ov.LastAppliedFaceValue = ov.CurrentValue;
                        ov.LastAppliedBodyValue = ov.CurrentValue;
                    }
                }

                if (allowBodyFlush)
                {
                    bool bodyChanged = float.IsNaN(ov.LastAppliedBodyValue)
                        || Mathf.Abs(ov.CurrentValue - ov.LastAppliedBodyValue) >= ChangeEpsilon;

                    if (bodyChanged)
                    {
                        if (!ov.IsStandardFaceKey)
                        {
                            QueueFullDirtyForOverride(ov, ref anyBodyNeedsFlush);
                        }
                        ov.LastAppliedBodyValue = ov.CurrentValue;
                    }
                }
            }

            if (anyBodyNeedsFlush || (allowBodyFlush && interval > 0f))
            {
                _bodyFlushTimer = 0f;
            }
        }

        /// <summary>
        /// Coalesced dirty-morph flush called from Plugin.LateUpdate().
        /// The Harmony prefix on FixBlendValues applies the override values even when invoked here.
        /// </summary>
        public void TickLateUpdate()
        {
            if (_disposed)
                return;

            int fullCount = _dirtyFullList.Count;
            int faceCount = _dirtyFaceList.Count;
            if (fullCount == 0 && faceCount == 0)
                return;

            for (int i = 0; i < fullCount; i++)
            {
                TMorph morph = _dirtyFullList[i];
                if (!ShapeKeyRegistry.IsMorphAlive(morph))
                    continue;

                try
                {
                    morph.FixBlendValues();
                    if (ShapeKeyRegistry.IsFaceMorph(morph))
                        morph.FixBlendValues_Face();
                }
                catch (Exception ex)
                {
                    if (_logger != null)
                        _logger.LogDebug("FixBlendValues failed on morph: " + ex.Message);
                }
            }

            for (int i = 0; i < faceCount; i++)
            {
                TMorph morph = _dirtyFaceList[i];
                if (_dirtyFullSet.Contains(morph))
                    continue;
                if (!ShapeKeyRegistry.IsMorphAlive(morph))
                    continue;

                try
                {
                    morph.FixBlendValues_Face();
                }
                catch (Exception ex)
                {
                    if (_logger != null)
                        _logger.LogDebug("FixBlendValues_Face failed on morph: " + ex.Message);
                }
            }

            _dirtyFullList.Clear();
            _dirtyFullSet.Clear();
            _dirtyFaceList.Clear();
            _dirtyFaceSet.Clear();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            try
            {
                ReleaseAllOverrides();
                TickLateUpdate();
            }
            catch
            {
                // Best-effort cleanup during plugin unload/shutdown.
            }

            RemoveHarmonyPatches();
            _disposed = true;
        }

        // ------------------------------------------------------------------
        // Runtime Control API
        // ------------------------------------------------------------------

        public void SetStatic(
            string keyName,
            float value,
            string slotFilter = null,
            ShapeKeyTargetScope scope = ShapeKeyTargetScope.ActiveVisibleMaids,
            string maidGuid = null)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return;

            string normalizedSlot = ShapeKeyCompat.NormalizeSlotFilter(slotFilter);
            string normalizedGuid = ShapeKeyCompat.NormalizeKey(maidGuid);

            ShapeKeyOverride ov;
            bool isNew = !_overrides.TryGetValue(normalizedKey, out ov);
            if (isNew)
            {
                ov = new ShapeKeyOverride
                {
                    KeyName = normalizedKey,
                    IsStandardFaceKey = ShapeKeyCompat.IsStandardFaceKey(normalizedKey)
                };
                _overrides[normalizedKey] = ov;
                _overrideList.Add(ov);
            }

            // Cancels any running animation on this key by switching cleanly to Static mode.
            ov.Mode = ShapeKeyOverrideMode.Static;
            ov.IsActive = true;
            ov.IsPaused = false;
            ov.CurrentValue = value;
            ov.SlotFilter = normalizedSlot;
            ov.TargetScope = scope;
            ov.TargetMaidGuid = normalizedGuid;
            ov.LastAppliedFaceValue = value;
            ov.LastAppliedBodyValue = value;

            _registry.BootstrapFromAllLoadedMaids();
            RefreshTargetMaidCache();
            ApplyOverrideToTargetMorphs(ov);
            QueueFullDirtyForOverride(ov);
        }

        public void StartAnimation(
            string keyName,
            float min,
            float max,
            float speed,
            string slotFilter = null,
            ShapeKeyStopBehavior stopBehavior = ShapeKeyStopBehavior.HoldCurrent,
            ShapeKeyTargetScope scope = ShapeKeyTargetScope.ActiveVisibleMaids,
            string maidGuid = null,
            ShapeKeyAnimMode animMode = ShapeKeyAnimMode.PingPong)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return;

            if (min > max)
            {
                float tmp = min;
                min = max;
                max = tmp;
            }

            float safeSpeed = speed > 0.0001f ? speed : 0.5f;
            string normalizedSlot = ShapeKeyCompat.NormalizeSlotFilter(slotFilter);
            string normalizedGuid = ShapeKeyCompat.NormalizeKey(maidGuid);

            ShapeKeyOverride ov;
            bool existed = _overrides.TryGetValue(normalizedKey, out ov);
            if (!existed)
            {
                ov = new ShapeKeyOverride
                {
                    KeyName = normalizedKey,
                    IsStandardFaceKey = ShapeKeyCompat.IsStandardFaceKey(normalizedKey),
                    CurrentValue = animMode == ShapeKeyAnimMode.Decrease ? max : min,
                    Increasing = animMode != ShapeKeyAnimMode.Decrease
                };
                _overrides[normalizedKey] = ov;
                _overrideList.Add(ov);
            }
            else
            {
                // Promote smoothly from current value if already inside [min, max].
                if (ov.CurrentValue < min || ov.CurrentValue > max)
                {
                    ov.CurrentValue = animMode == ShapeKeyAnimMode.Decrease ? max : min;
                }
                ov.Increasing = animMode != ShapeKeyAnimMode.Decrease;
            }

            ov.Mode = ShapeKeyOverrideMode.Animating;
            ov.AnimMode = animMode;
            ov.IsActive = true;
            ov.IsPaused = false;
            ov.MinValue = min;
            ov.MaxValue = max;
            ov.Speed = safeSpeed;
            ov.StopBehavior = stopBehavior;
            ov.SlotFilter = normalizedSlot;
            ov.TargetScope = scope;
            ov.TargetMaidGuid = normalizedGuid;
            ov.RandomCountdown = 0f;
            // Reset one-way phase when switching into (or restarting) an easing-curve / spring mode
            // so the previous animation's progress never leaks into the new curve.
            if (IsCurveAnimMode(animMode))
                ov.Phase = 0f;
            ov.LastAppliedFaceValue = float.NaN;
            ov.LastAppliedBodyValue = float.NaN;

            _registry.BootstrapFromAllLoadedMaids();
            RefreshTargetMaidCache();
            ApplyOverrideToTargetMorphs(ov);
            QueueFullDirtyForOverride(ov);
        }

        public void StopAnimation(string keyName, ShapeKeyStopBehavior? overrideStopBehavior = null)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return;

            ShapeKeyOverride ov;
            if (!_overrides.TryGetValue(normalizedKey, out ov))
                return;

            ShapeKeyStopBehavior behavior = overrideStopBehavior.HasValue
                ? overrideStopBehavior.Value
                : ov.StopBehavior;

            switch (behavior)
            {
                case ShapeKeyStopBehavior.HoldCurrent:
                    ov.Mode = ShapeKeyOverrideMode.Static;
                    ov.IsPaused = false;
                    ov.LastAppliedFaceValue = ov.CurrentValue;
                    ov.LastAppliedBodyValue = ov.CurrentValue;
                    QueueFullDirtyForOverride(ov);
                    break;

                case ShapeKeyStopBehavior.ResetToZero:
                    RemoveOverrideInternal(normalizedKey, ov, false, true);
                    break;

                case ShapeKeyStopBehavior.ReleaseToGame:
                default:
                    RemoveOverrideInternal(normalizedKey, ov, true, false);
                    break;
            }
        }

        public void TogglePauseAnimation(string keyName)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return;

            ShapeKeyOverride ov;
            if (_overrides.TryGetValue(normalizedKey, out ov) && ov.Mode == ShapeKeyOverrideMode.Animating)
            {
                ov.IsPaused = !ov.IsPaused;
            }
        }

        public void ReleaseOverride(string keyName)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return;

            ShapeKeyOverride ov;
            if (!_overrides.TryGetValue(normalizedKey, out ov))
                return;

            RemoveOverrideInternal(normalizedKey, ov, true, false);
        }

        public void ReleaseAllOverrides()
        {
            if (_disposed)
                return;

            if (_overrides.Count == 0 && _previewOverride == null)
                return;

            _overrides.Clear();
            _overrideList.Clear();
            _previewOverride = null;
            RestoreAllCapturedOriginals();
            _registry.PruneDestroyedMorphs();
        }

        public void SetPreview(string keyName, float value, string slotFilter = null)
        {
            if (_disposed)
                return;

            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
            {
                ClearPreview();
                return;
            }

            string normalizedSlot = ShapeKeyCompat.NormalizeSlotFilter(slotFilter);

            bool targetChanged = _previewOverride == null
                || !ShapeKeyCompat.EqualsOrdinalIgnoreCase(_previewOverride.KeyName, normalizedKey)
                || !ShapeKeyCompat.EqualsOrdinalIgnoreCase(_previewOverride.SlotFilter, normalizedSlot);

            if (targetChanged && _previewOverride != null)
            {
                ClearPreview();
            }

            if (_previewOverride == null)
            {
                _previewOverride = new ShapeKeyOverride
                {
                    KeyName = normalizedKey,
                    SlotFilter = normalizedSlot,
                    TargetScope = ShapeKeyTargetScope.ActiveVisibleMaids,
                    Mode = ShapeKeyOverrideMode.Static,
                    IsActive = true,
                    IsPaused = false,
                    CurrentValue = value,
                    IsPreview = true,
                    IsStandardFaceKey = ShapeKeyCompat.IsStandardFaceKey(normalizedKey)
                };

                _registry.BootstrapFromAllLoadedMaids();
                RefreshTargetMaidCache();
                ApplyOverrideToTargetMorphs(_previewOverride);
            }
            else
            {
                _previewOverride.CurrentValue = value;
            }

            QueueFullDirtyForOverride(_previewOverride);
        }

        public void ClearPreview()
        {
            if (_disposed || _previewOverride == null)
                return;

            ShapeKeyOverride preview = _previewOverride;
            _previewOverride = null;

            _registry.PruneDestroyedMorphs();
            HashSet<Maid> targets = ResolveActiveTargetMaids();
            _registry.CopyActiveMorphsTo(_morphScratch);
            for (int i = 0; i < _morphScratch.Count; i++)
            {
                TMorph morph = _morphScratch[i];
                if (morph == null || morph.hash == null || morph.MorphCount <= 0)
                    continue;

                int blendIndex;
                if (!ShapeKeyRegistry.TryResolveBlendIndexExact(morph, preview.KeyName, out blendIndex))
                    continue;

                if (IsBlendIndexClaimedByActiveOverrides(morph, blendIndex))
                {
                    // Underlying active override still owns this index: re-stamp and refresh.
                    for (int j = 0; j < _overrideList.Count; j++)
                    {
                        ShapeKeyOverride ov = _overrideList[j];
                        if (ov != null && ov.IsActive)
                            ApplyOverrideToMorph(morph, ov, false, targets);
                    }
                    QueueFullDirty(morph);
                    continue;
                }

                float restoreVal = TakeCapturedOriginal(morph, blendIndex);
                ApplyBlendValue(morph, blendIndex, restoreVal);
                QueueFullDirty(morph);
            }
        }

        // ------------------------------------------------------------------
        // Query API (for UI & VoiceCommandRegistry)
        // ------------------------------------------------------------------

        public List<ShapeKeyOverride> GetActiveOverridesSnapshot()
        {
            List<ShapeKeyOverride> snapshot = new List<ShapeKeyOverride>(_overrideList.Count);
            for (int i = 0; i < _overrideList.Count; i++)
            {
                snapshot.Add(_overrideList[i].Clone());
            }
            return snapshot;
        }

        public bool IsKeyLoadedOnAnyTargetMaid(string keyName, string slotFilter = null)
        {
            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return false;

            string normalizedSlot = ShapeKeyCompat.NormalizeSlotFilter(slotFilter);
            List<Maid> maids = GetTargetMaidListForQuery();

            for (int m = 0; m < maids.Count; m++)
            {
                Maid maid = maids[m];
                if (maid == null || maid.body0 == null)
                    continue;

                _skinQueryScratch.Clear();
                ShapeKeyRegistry.EnumerateBodySkins(maid.body0, _skinQueryScratch);
                for (int s = 0; s < _skinQueryScratch.Count; s++)
                {
                    TBodySkin skin = _skinQueryScratch[s];
                    if (skin == null || skin.morph == null || !ShapeKeyRegistry.IsMorphReady(skin.morph))
                        continue;

                    if (!ShapeKeyRegistry.MatchesSlotFilter(skin.morph, normalizedSlot))
                        continue;

                    int idx;
                    if (ShapeKeyRegistry.TryResolveBlendIndex(skin.morph, normalizedKey, out idx))
                        return true;
                }
            }

            return false;
        }

        public bool IsOverrideActive(string keyName)
        {
            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return false;

            ShapeKeyOverride ov;
            return _overrides.TryGetValue(normalizedKey, out ov) && ov.IsActive;
        }

        public bool IsAnimationRunning(string keyName)
        {
            string normalizedKey = ShapeKeyCompat.NormalizeKey(keyName);
            if (normalizedKey == null)
                return false;

            ShapeKeyOverride ov;
            return _overrides.TryGetValue(normalizedKey, out ov)
                && ov.IsActive
                && ov.Mode == ShapeKeyOverrideMode.Animating
                && !ov.IsPaused;
        }

        public List<DiscoveredShapeKeyInfo> DiscoverShapeKeys(
            Maid specificMaid = null,
            bool filterCommonKeys = true,
            bool includeBlacklisted = false)
        {
            return _discoveryService.Discover(specificMaid, filterCommonKeys, includeBlacklisted);
        }

        // ------------------------------------------------------------------
        // Internal Callbacks from ShapeKeyHarmonyPatches
        // ------------------------------------------------------------------

        internal void OnMorphConstructed(TMorph morph)
        {
            if (_disposed || morph == null)
                return;

            _registry.RegisterMorph(morph);
        }

        internal void OnMorphInitialized(TMorph morph)
        {
            if (_disposed || morph == null)
                return;

            _registry.RegisterMorph(morph);

            if (_overrideList.Count == 0 && _previewOverride == null)
                return;

            if (ApplyAllOverridesToMorph(morph))
            {
                QueueFullDirty(morph);
            }
        }

        internal void OnMorphDeleted(TMorph morph)
        {
            if (_disposed || morph == null)
                return;

            _registry.UnregisterMorph(morph);
            _originalValues.Remove(morph);
            if (_dirtyFullSet.Remove(morph))
                _dirtyFullList.Remove(morph);
            if (_dirtyFaceSet.Remove(morph))
                _dirtyFaceList.Remove(morph);
        }

        internal void OnMaidPropsOrMaskChanged(Maid maid)
        {
            if (_disposed || maid == null)
                return;

            _registry.RegisterMorphsForMaid(maid);

            if (_overrideList.Count == 0 && _previewOverride == null)
                return;

            _skinQueryScratch.Clear();
            ShapeKeyRegistry.EnumerateBodySkins(maid.body0, _skinQueryScratch);
            for (int i = 0; i < _skinQueryScratch.Count; i++)
            {
                TBodySkin skin = _skinQueryScratch[i];
                if (skin != null && skin.morph != null)
                {
                    if (ApplyAllOverridesToMorph(skin.morph))
                    {
                        QueueFullDirty(skin.morph);
                    }
                }
            }
        }

        /// <summary>
        /// Hot-path Harmony Prefix delegate. Applies all active overrides (and the preview override)
        /// whose key exists in this morph, directly via morph.hash (ShapekeyMaster-style).
        /// </summary>
        internal void OnFixBlendValuesPrefix(TMorph morph, bool isFaceFix)
        {
            if (_disposed || morph == null || morph.hash == null || morph.MorphCount <= 0)
                return;

            if (_overrideList.Count == 0 && _previewOverride == null)
                return;

            HashSet<Maid> targets = ResolveActiveTargetMaids();

            for (int i = 0; i < _overrideList.Count; i++)
            {
                ApplyOverrideToMorph(morph, _overrideList[i], false, targets);
            }

            if (_previewOverride != null)
            {
                ApplyOverrideToMorph(morph, _previewOverride, false, targets);
            }
        }

        // ------------------------------------------------------------------
        // Internal Helpers
        // ------------------------------------------------------------------

        private void RemoveOverrideInternal(string normalizedKey, ShapeKeyOverride ov, bool restoreOriginals, bool forceZero)
        {
            _overrides.Remove(normalizedKey);
            _overrideList.Remove(ov);

            _registry.PruneDestroyedMorphs();
            _registry.CopyActiveMorphsTo(_morphScratch);
            for (int i = 0; i < _morphScratch.Count; i++)
            {
                TMorph morph = _morphScratch[i];
                if (morph == null || morph.hash == null || morph.MorphCount <= 0)
                    continue;

                int blendIndex;
                if (!ShapeKeyRegistry.TryResolveBlendIndexExact(morph, ov.KeyName, out blendIndex))
                    continue;

                if (IsBlendIndexClaimedByActiveOverrides(morph, blendIndex))
                    continue;

                float targetVal = 0f;
                if (restoreOriginals && !forceZero)
                {
                    targetVal = TakeCapturedOriginal(morph, blendIndex);
                }
                else
                {
                    RemoveCapturedOriginal(morph, blendIndex);
                }

                ApplyBlendValue(morph, blendIndex, targetVal);
                QueueFullDirty(morph);
            }
        }

        private bool IsBlendIndexClaimedByActiveOverrides(TMorph morph, int blendIndex)
        {
            for (int i = 0; i < _overrideList.Count; i++)
            {
                ShapeKeyOverride other = _overrideList[i];
                if (other == null || !other.IsActive)
                    continue;

                int otherIdx;
                if (ShapeKeyRegistry.TryResolveBlendIndexExact(morph, other.KeyName, out otherIdx) && otherIdx == blendIndex)
                    return true;
            }

            return false;
        }

        private void ApplyOverrideToTargetMorphs(ShapeKeyOverride ov)
        {
            if (ov == null)
                return;

            _registry.PruneDestroyedMorphs();
            HashSet<Maid> targets = ResolveActiveTargetMaids();
            _registry.CopyActiveMorphsTo(_morphScratch);
            for (int i = 0; i < _morphScratch.Count; i++)
            {
                ApplyOverrideToMorph(_morphScratch[i], ov, false, targets);
            }
        }

        private bool ApplyAllOverridesToMorph(TMorph morph)
        {
            if (morph == null || morph.hash == null || morph.MorphCount <= 0)
                return false;

            HashSet<Maid> targets = ResolveActiveTargetMaids();
            bool applied = false;
            for (int i = 0; i < _overrideList.Count; i++)
            {
                applied |= ApplyOverrideToMorph(morph, _overrideList[i], false, targets);
            }

            if (_previewOverride != null)
            {
                applied |= ApplyOverrideToMorph(morph, _previewOverride, false, targets);
            }

            return applied;
        }

        private bool ApplyOverrideToMorph(TMorph morph, ShapeKeyOverride ov, bool releaseOnly, HashSet<Maid> targets)
        {
            if (morph == null || ov == null || !ov.IsActive || morph.hash == null || morph.MorphCount <= 0)
                return false;

            if (!releaseOnly)
            {
                Maid owner = ShapeKeyRegistry.GetOwningMaid(morph);
                if (!ShapeKeyRegistry.MatchesMaidScope(owner, ov, targets))
                    return false;

                if (!ShapeKeyRegistry.MatchesSlotFilter(morph, ov.SlotFilter))
                    return false;
            }

            int blendIndex;
            if (!ShapeKeyRegistry.TryResolveBlendIndexExact(morph, ov.KeyName, out blendIndex))
                return false;

            CaptureOriginalValueIfNeeded(morph, blendIndex);
            ApplyBlendValue(morph, blendIndex, ov.CurrentValue);
            return true;
        }

        private static void ApplyBlendValue(TMorph morph, int blendIndex, float value)
        {
            if (morph == null || blendIndex < 0 || blendIndex >= morph.MorphCount)
                return;

            float[] backup = ShapeKeyRegistry.GetBlendValuesBackup(morph);
            int backupLen = backup != null ? backup.Length : 0;

            try
            {
                morph.SetBlendValues(blendIndex, value);
                if ((uint)blendIndex < (uint)backupLen)
                    backup[blendIndex] = value;
            }
            catch
            {
                // Protect the game's render/morph loop against malformed modded meshes.
            }
        }

        private void CaptureOriginalValueIfNeeded(TMorph morph, int blendIndex)
        {
            Dictionary<int, float> morphOriginals;
            if (!_originalValues.TryGetValue(morph, out morphOriginals))
            {
                morphOriginals = new Dictionary<int, float>();
                _originalValues[morph] = morphOriginals;
            }

            if (!morphOriginals.ContainsKey(blendIndex))
            {
                morphOriginals[blendIndex] = ShapeKeyRegistry.SafeGetBlendValue(morph, blendIndex);
            }
        }

        private float TakeCapturedOriginal(TMorph morph, int blendIndex)
        {
            Dictionary<int, float> morphOriginals;
            if (!_originalValues.TryGetValue(morph, out morphOriginals))
                return 0f;

            float value;
            if (!morphOriginals.TryGetValue(blendIndex, out value))
                return 0f;

            morphOriginals.Remove(blendIndex);
            if (morphOriginals.Count == 0)
                _originalValues.Remove(morph);

            return value;
        }

        private void RemoveCapturedOriginal(TMorph morph, int blendIndex)
        {
            Dictionary<int, float> morphOriginals;
            if (!_originalValues.TryGetValue(morph, out morphOriginals))
                return;

            morphOriginals.Remove(blendIndex);
            if (morphOriginals.Count == 0)
                _originalValues.Remove(morph);
        }

        private void RestoreAllCapturedOriginals()
        {
            if (_originalValues.Count == 0)
                return;

            foreach (KeyValuePair<TMorph, Dictionary<int, float>> kvp in _originalValues)
            {
                TMorph morph = kvp.Key;
                if (!ShapeKeyRegistry.IsMorphAlive(morph))
                    continue;

                foreach (KeyValuePair<int, float> pair in kvp.Value)
                {
                    ApplyBlendValue(morph, pair.Key, pair.Value);
                    QueueFullDirty(morph);
                }
            }

            _originalValues.Clear();
        }

        private void ReapplyAllOverridesAndFlush()
        {
            _registry.PruneDestroyedMorphs();
            HashSet<Maid> targets = ResolveActiveTargetMaids();
            _registry.CopyActiveMorphsTo(_morphScratch);

            for (int i = 0; i < _morphScratch.Count; i++)
            {
                TMorph morph = _morphScratch[i];
                bool applied = false;
                for (int j = 0; j < _overrideList.Count; j++)
                {
                    applied |= ApplyOverrideToMorph(morph, _overrideList[j], false, targets);
                }
                if (_previewOverride != null)
                {
                    applied |= ApplyOverrideToMorph(morph, _previewOverride, false, targets);
                }
                if (applied)
                    QueueFullDirty(morph);
            }
        }

        private void QueueFullDirtyForOverride(ShapeKeyOverride ov)
        {
            bool unused = false;
            QueueFullDirtyForOverride(ov, ref unused);
        }

        private void QueueFullDirtyForOverride(ShapeKeyOverride ov, ref bool anyBodyNeedsFlush)
        {
            if (ov == null)
                return;

            _registry.CopyActiveMorphsTo(_morphScratch);
            if (_morphScratch.Count == 0)
                return;

            HashSet<Maid> targets = ResolveActiveTargetMaids();
            for (int i = 0; i < _morphScratch.Count; i++)
            {
                TMorph morph = _morphScratch[i];
                if (morph == null || morph.hash == null || morph.MorphCount <= 0)
                    continue;

                Maid owner = ShapeKeyRegistry.GetOwningMaid(morph);
                if (!ShapeKeyRegistry.MatchesMaidScope(owner, ov, targets))
                    continue;

                if (!ShapeKeyRegistry.MatchesSlotFilter(morph, ov.SlotFilter))
                    continue;

                int blendIndex;
                if (!ShapeKeyRegistry.TryResolveBlendIndexExact(morph, ov.KeyName, out blendIndex))
                    continue;

                QueueFullDirty(morph);
                anyBodyNeedsFlush = true;
            }
        }

        private void QueueFaceDirtyForOverride(ShapeKeyOverride ov)
        {
            if (ov == null)
                return;

            _registry.CopyActiveMorphsTo(_morphScratch);
            if (_morphScratch.Count == 0)
                return;

            HashSet<Maid> targets = ResolveActiveTargetMaids();
            for (int i = 0; i < _morphScratch.Count; i++)
            {
                TMorph morph = _morphScratch[i];
                if (morph == null || morph.hash == null || morph.MorphCount <= 0)
                    continue;

                if (!ShapeKeyRegistry.IsFaceMorph(morph))
                    continue;

                Maid owner = ShapeKeyRegistry.GetOwningMaid(morph);
                if (!ShapeKeyRegistry.MatchesMaidScope(owner, ov, targets))
                    continue;

                if (!ShapeKeyRegistry.MatchesSlotFilter(morph, ov.SlotFilter))
                    continue;

                int blendIndex;
                if (!ShapeKeyRegistry.TryResolveBlendIndexExact(morph, ov.KeyName, out blendIndex))
                    continue;

                QueueFaceDirty(morph);
            }
        }

        private void QueueFullDirty(TMorph morph)
        {
            if (morph != null && _dirtyFullSet.Add(morph))
                _dirtyFullList.Add(morph);
        }

        private void QueueFaceDirty(TMorph morph)
        {
            if (morph != null && !_dirtyFullSet.Contains(morph) && _dirtyFaceSet.Add(morph))
                _dirtyFaceList.Add(morph);
        }

        private HashSet<Maid> ResolveActiveTargetMaids()
        {
            return _cachedTargetMaids;
        }

        private void RefreshTargetMaidCache()
        {
            _targetMaidScratch.Clear();
            if (_targetMaidProvider != null)
            {
                try
                {
                    List<Maid> provided = _targetMaidProvider();
                    if (provided != null)
                    {
                        for (int i = 0; i < provided.Count; i++)
                        {
                            if (provided[i] != null)
                                _targetMaidScratch.Add(provided[i]);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_logger != null)
                        _logger.LogDebug("Target maid provider threw: " + ex.Message);
                }
            }

            _cachedTargetMaids.Clear();
            foreach (Maid m in _targetMaidScratch)
                _cachedTargetMaids.Add(m);
        }

        private List<Maid> GetTargetMaidListForQuery()
        {
            if (_targetMaidProvider != null)
            {
                try
                {
                    List<Maid> provided = _targetMaidProvider();
                    if (provided != null && provided.Count > 0)
                        return provided;
                }
                catch
                {
                    // Fallback below.
                }
            }

            List<Maid> visible = ShapeKeyRegistry.CollectVisibleActiveMaids();
            if (visible.Count > 0)
                return visible;

            return ShapeKeyRegistry.CollectAllLoadedMaids();
        }

        private static bool IsCurveAnimMode(ShapeKeyAnimMode mode)
        {
            return mode == ShapeKeyAnimMode.SlowFastSlow ||
                   mode == ShapeKeyAnimMode.FastSlowFast ||
                   mode == ShapeKeyAnimMode.EaseOut ||
                   mode == ShapeKeyAnimMode.EaseIn ||
                   mode == ShapeKeyAnimMode.Spring;
        }

        private static void AdvanceAnimation(ShapeKeyOverride ov, float dt)
        {
            float min = ov.MinValue;
            float max = ov.MaxValue;
            float span = max - min;

            if (span <= 0.00001f)
            {
                ov.CurrentValue = min;
                return;
            }

            float step = ov.Speed * dt;

            switch (ov.AnimMode)
            {
                case ShapeKeyAnimMode.Increase:
                {
                    float next = ov.CurrentValue + step;
                    if (next >= max)
                    {
                        next = min + (next - min) % span;
                    }
                    ov.CurrentValue = Mathf.Clamp(next, min, max);
                    return;
                }

                case ShapeKeyAnimMode.Decrease:
                {
                    float next = ov.CurrentValue - step;
                    if (next <= min)
                    {
                        next = max - (min - next) % span;
                    }
                    ov.CurrentValue = Mathf.Clamp(next, min, max);
                    return;
                }

                case ShapeKeyAnimMode.Random:
                {
                    // Speed is interpreted as jumps per second for Random mode.
                    ov.RandomCountdown -= dt;
                    if (ov.RandomCountdown <= 0f)
                    {
                        ov.CurrentValue = UnityEngine.Random.Range(min, max);
                        ov.RandomCountdown = 1f / Mathf.Max(0.01f, ov.Speed);
                    }
                    return;
                }

                case ShapeKeyAnimMode.SlowFastSlow:
                case ShapeKeyAnimMode.FastSlowFast:
                case ShapeKeyAnimMode.EaseOut:
                case ShapeKeyAnimMode.EaseIn:
                case ShapeKeyAnimMode.Spring:
                    ov.CurrentValue = ComputeCurve(ov, min, max, span, step);
                    return;

                case ShapeKeyAnimMode.PingPong:
                default:
                    break;
            }

            if (step <= 0f)
                return;

            float nextPingPong = ov.CurrentValue + (ov.Increasing ? step : -step);

            if (nextPingPong >= max)
            {
                float overshoot = nextPingPong - max;
                float cycle = span * 2f;
                overshoot = overshoot % cycle;
                if (overshoot <= span)
                {
                    nextPingPong = max - overshoot;
                    ov.Increasing = false;
                }
                else
                {
                    nextPingPong = min + (overshoot - span);
                    ov.Increasing = true;
                }
            }
            else if (nextPingPong <= min)
            {
                float overshoot = min - nextPingPong;
                float cycle = span * 2f;
                overshoot = overshoot % cycle;
                if (overshoot <= span)
                {
                    nextPingPong = min + overshoot;
                    ov.Increasing = true;
                }
                else
                {
                    nextPingPong = max - (overshoot - span);
                    ov.Increasing = false;
                }
            }

            ov.CurrentValue = Mathf.Clamp(nextPingPong, min, max);
        }

        /// <summary>
        ///     Easing-curve and damped-spring ping-pong playback (ported from ShapeAnimator's AnimatorEngine).
        ///     Phase is the one-way normalized progress [0, 1]; the outbound and return legs each play the
        ///     same easing curve in full, flipping direction once the end point is reached. Speed is the
        ///     one-way progress advance per second (same scale as PingPong's units-per-second).
        /// </summary>
        private static float ComputeCurve(ShapeKeyOverride ov, float min, float max, float span, float step)
        {
            // step == Speed * dt, and each leg of the curve takes 1 / Speed seconds,
            // so phase advances by Speed * dt per tick (capped at 1 per leg, like Repeat).
            float advance = step;
            bool ascending = ov.Increasing;
            float phase = ov.Phase;

            if (advance > 0f)
            {
                phase += advance;
                int guard = 0;
                while (phase > 1f && guard++ < 8)
                {
                    phase -= 1f;
                    ascending = !ascending;
                }

                ov.Phase = Mathf.Clamp01(phase);
                ov.Increasing = ascending;
            }

            // Outbound: min + span * curve(t); return leg mirrors it as max - span * curve(t),
            // so both legs keep the curve's own easing shape instead of its inverse function.
            float shaped = EvaluateCurve(ov.AnimMode, ov.Phase);
            float value = ascending ? min + span * shaped : max - span * shaped;
            return Mathf.Clamp(value, min, max);
        }

        /// <summary>
        ///     Curve evaluation: t is the normalized one-way progress in [0, 1]; returns a 0..1 shaping factor.
        /// </summary>
        private static float EvaluateCurve(ShapeKeyAnimMode mode, float t)
        {
            t = Mathf.Clamp01(t);

            switch (mode)
            {
                // Slow at both ends, fast in the middle: cubic SmoothStep (zero slope at both ends).
                case ShapeKeyAnimMode.SlowFastSlow:
                    return t * t * (3f - 2f * t);

                // Fast at both ends, slow in the middle: linear + cosine correction (monotonic).
                case ShapeKeyAnimMode.FastSlowFast:
                    return t + 0.8f * Mathf.Sin(2f * Mathf.PI * t) / (2f * Mathf.PI);

                // Ease-out cubic: fastest start, decelerating to zero at the end point.
                case ShapeKeyAnimMode.EaseOut:
                {
                    float inv = 1f - t;
                    return 1f - inv * inv * inv;
                }

                // Ease-in cubic: starts from rest and keeps accelerating.
                case ShapeKeyAnimMode.EaseIn:
                    return t * t * t;

                // Damped spring: under-damped second-order step response with visible overshoot bounce.
                case ShapeKeyAnimMode.Spring:
                {
                    if (t <= 0f)
                        return 0f;
                    if (t >= 1f)
                        return 1f;

                    const float decay = 4f;
                    const float omega = 10f;
                    float envelope = Mathf.Exp(-decay * t);
                    float oscillation = Mathf.Cos(omega * t) + (decay / omega) * Mathf.Sin(omega * t);
                    float raw = 1f - envelope * oscillation;

                    // Soft-fold the overshoot beyond 1 back inside the range (~14% first bounce).
                    const float overshootScale = 0.5f;
                    if (raw > 1f)
                        return 1f - (raw - 1f) * overshootScale;
                    if (raw < 0f)
                        return -raw * overshootScale;
                    return raw;
                }

                default:
                    return t;
            }
        }
    }
}
