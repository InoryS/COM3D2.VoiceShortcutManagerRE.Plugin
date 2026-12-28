using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;

namespace COM3D2.VoiceShortcutManagerRE.Plugin.ShapeKeys
{
    /// <summary>
    /// Lean morph registry modeled after COM3D2.ShapekeyMaster: only tracks live TMorph instances
    /// and offers static lookup helpers. Values are applied directly from the FixBlendValues / FixBlendValues_Face
    /// harmony prefixes by looking up morph.hash, with no pre-bound binding tables.
    /// </summary>
    internal sealed class ShapeKeyRegistry
    {
        private const BindingFlags DeclaredInstanceFlags =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly;

        // Cached separately per declared type because BlendValuesBackup is private at runtime
        // AND shadowed (`new`) on TMorphSkin in COM3D2.5!
        private static readonly FieldInfo MorphBlendValuesBackupField =
            typeof(TMorph).GetField("BlendValuesBackup", DeclaredInstanceFlags);

#if COM3D25_UNITY_2022
        private static readonly FieldInfo MorphSkinBlendValuesBackupField =
            typeof(TMorphSkin).GetField("BlendValuesBackup", DeclaredInstanceFlags);
#endif

        private static readonly FieldInfo StockNpcMaidListField =
            typeof(CharacterMgr).GetField("m_listStockNpcMaid", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        private readonly ManualLogSource _logger;
        private readonly HashSet<TMorph> _activeMorphs = new HashSet<TMorph>();
        private readonly List<TMorph> _pruneBuffer = new List<TMorph>(16);
        private readonly List<TBodySkin> _skinBuffer = new List<TBodySkin>(64);

        public ShapeKeyRegistry(ManualLogSource logger)
        {
            _logger = logger;
        }

        public int ActiveMorphCount
        {
            get { return _activeMorphs.Count; }
        }

        public void CopyActiveMorphsTo(List<TMorph> buffer)
        {
            if (buffer == null)
                return;

            buffer.Clear();
            foreach (TMorph morph in _activeMorphs)
            {
                buffer.Add(morph);
            }
        }

        public bool RegisterMorph(TMorph morph)
        {
            if (morph == null)
                return false;

            return _activeMorphs.Add(morph);
        }

        public void UnregisterMorph(TMorph morph)
        {
            if (morph == null)
                return;

            _activeMorphs.Remove(morph);
        }

        public int PruneDestroyedMorphs()
        {
            _pruneBuffer.Clear();
            foreach (TMorph morph in _activeMorphs)
            {
                if (!IsMorphAlive(morph))
                    _pruneBuffer.Add(morph);
            }

            for (int i = 0; i < _pruneBuffer.Count; i++)
            {
                _activeMorphs.Remove(_pruneBuffer[i]);
            }

            return _pruneBuffer.Count;
        }

        public void BootstrapFromAllLoadedMaids()
        {
            List<Maid> maids = CollectAllLoadedMaids();
            for (int i = 0; i < maids.Count; i++)
            {
                RegisterMorphsForMaid(maids[i]);
            }
        }

        public void RegisterMorphsForMaid(Maid maid)
        {
            if (maid == null || maid.body0 == null)
                return;

            _skinBuffer.Clear();
            EnumerateBodySkins(maid.body0, _skinBuffer);
            for (int i = 0; i < _skinBuffer.Count; i++)
            {
                TBodySkin skin = _skinBuffer[i];
                if (skin != null && skin.morph != null)
                    _activeMorphs.Add(skin.morph);
            }
        }

        /// <summary>
        /// Hot-path variant: exact case lookup only (no allocation, no Hashtable scan).
        /// </summary>
        public static bool TryResolveBlendIndexExact(TMorph morph, string keyName, out int blendIndex)
        {
            blendIndex = -1;
            if (morph == null || morph.hash == null || string.IsNullOrEmpty(keyName))
                return false;

            object raw = morph.hash[keyName];
            if (!(raw is int))
                return false;

            int idx = (int)raw;
            if (idx < 0 || idx >= morph.MorphCount)
                return false;

            blendIndex = idx;
            return true;
        }

        /// <summary>
        /// Case-insensitive tolerant lookup for command setup / UI operations.
        /// </summary>
        public static bool TryResolveBlendIndex(TMorph morph, string keyName, out int blendIndex)
        {
            blendIndex = -1;
            if (morph == null || morph.hash == null || ShapeKeyCompat.IsNullOrWhiteSpace(keyName))
                return false;

            object raw = morph.hash[keyName];
            if (raw == null)
            {
                // Fallback case-insensitive lookup only during explicit command/UI operations.
                foreach (DictionaryEntry de in morph.hash)
                {
                    string existingKey = de.Key as string;
                    if (existingKey != null && ShapeKeyCompat.EqualsOrdinalIgnoreCase(existingKey, keyName))
                    {
                        raw = de.Value;
                        break;
                    }
                }
            }

            if (!(raw is int))
                return false;

            int idx = (int)raw;
            if (idx < 0 || idx >= morph.MorphCount)
                return false;

            blendIndex = idx;
            return true;
        }

        public static float SafeGetBlendValue(TMorph morph, int index)
        {
            if (morph == null || index < 0 || index >= morph.MorphCount)
                return 0f;

            try
            {
                return morph.GetBlendValues(index);
            }
            catch
            {
                return 0f;
            }
        }

        public static float[] GetBlendValuesBackup(TMorph morph)
        {
            if (morph == null)
                return null;

#if COM3D25_UNITY_2022
            if (morph is TMorphSkin)
            {
                return MorphSkinBlendValuesBackupField != null
                    ? MorphSkinBlendValuesBackupField.GetValue(morph) as float[]
                    : null;
            }
#endif

            return MorphBlendValuesBackupField != null
                ? MorphBlendValuesBackupField.GetValue(morph) as float[]
                : null;
        }

        public static bool IsMorphAlive(TMorph morph)
        {
            return morph != null
                && morph.bodyskin != null
                && morph.bodyskin.obj != null
                && morph.bodyskin.body != null
                && morph.bodyskin.body.maid != null;
        }

        public static bool IsMorphReady(TMorph morph)
        {
            return IsMorphAlive(morph)
                && morph.hash != null
                && morph.MorphCount > 0;
        }

        public static Maid GetOwningMaid(TMorph morph)
        {
            if (morph == null || morph.bodyskin == null || morph.bodyskin.body == null)
                return null;

            return morph.bodyskin.body.maid;
        }

        public static bool IsFaceMorph(TMorph morph)
        {
            if (morph == null || morph.bodyskin == null)
                return false;

            TBody body = morph.bodyskin.body;
            if (body != null && body.Face != null && body.Face.morph == morph)
                return true;

            return ShapeKeyCompat.EqualsOrdinalIgnoreCase(morph.bodyskin.Category, "head");
        }

        public static bool MatchesMaidScope(Maid maid, ShapeKeyOverride ov, HashSet<Maid> activeTargetMaids)
        {
            if (maid == null || ov == null)
                return false;

            switch (ov.TargetScope)
            {
                case ShapeKeyTargetScope.AllLoadedMaids:
                    return maid.body0 != null;

                case ShapeKeyTargetScope.SpecificMaid:
                    if (ShapeKeyCompat.IsNullOrWhiteSpace(ov.TargetMaidGuid) || maid.status == null)
                        return false;

                    if (ShapeKeyCompat.EqualsOrdinalIgnoreCase(maid.status.guid, ov.TargetMaidGuid))
                        return true;

                    return ShapeKeyCompat.EqualsOrdinalIgnoreCase(maid.status.fullNameJpStyle, ov.TargetMaidGuid);

                case ShapeKeyTargetScope.ActiveVisibleMaids:
                default:
                    if (activeTargetMaids != null && activeTargetMaids.Count > 0)
                        return activeTargetMaids.Contains(maid);

                    return maid.isActiveAndEnabled && maid.Visible;
            }
        }

        public static bool MatchesSlotFilter(TMorph morph, string slotFilter)
        {
            if (ShapeKeyCompat.IsNullOrWhiteSpace(slotFilter))
                return true;

            if (morph == null || morph.bodyskin == null)
                return false;

            if (ShapeKeyCompat.EqualsOrdinalIgnoreCase(morph.bodyskin.Category, slotFilter))
                return true;

            return ShapeKeyCompat.EqualsOrdinalIgnoreCase(morph.bodyskin.SlotId.ToString(), slotFilter);
        }

        /// <summary>
        /// Version-safe slot enumeration across COM3D2 2.x (List&lt;TBodySkin&gt;)
        /// and COM3D2.5 3.x (TBody.Slot with parent slots + CRC child sub-slots),
        /// deduplicated by TBodySkin reference.
        /// </summary>
        public static void EnumerateBodySkins(TBody body, List<TBodySkin> output)
        {
            if (body == null || output == null)
                return;

            HashSet<TBodySkin> seen = new HashSet<TBodySkin>();

            if (body.Face != null && seen.Add(body.Face))
                output.Add(body.Face);

            if (body.goSlot == null)
                return;

#if COM3D25_UNITY_2022
            TBody.Slot slots = body.goSlot;
            int parentCount = slots.Count;
            for (int i = 0; i < parentCount; i++)
            {
                TBodySkin parent = slots[i];
                if (parent != null && seen.Add(parent))
                    output.Add(parent);

                if (slots.HasChildren(i))
                {
                    int childCount = slots.CountChildren(i);
                    for (int j = 0; j < childCount; j++)
                    {
                        TBodySkin child = slots[i, j];
                        if (child != null && seen.Add(child))
                            output.Add(child);
                    }
                }
            }
#else
            List<TBodySkin> slots = body.goSlot;
            int count = slots.Count;
            for (int i = 0; i < count; i++)
            {
                TBodySkin skin = slots[i];
                if (skin != null && seen.Add(skin))
                    output.Add(skin);
            }
#endif
        }

        public static List<Maid> CollectAllLoadedMaids()
        {
            List<Maid> result = new List<Maid>();
            HashSet<Maid> seen = new HashSet<Maid>();

            GameMain gameMain = GameMain.Instance;
            if (gameMain == null || gameMain.CharacterMgr == null)
                return result;

            CharacterMgr cm = gameMain.CharacterMgr;

            try
            {
                int activeCount = cm.GetMaidCount();
                for (int i = 0; i < activeCount; i++)
                {
                    Maid maid = cm.GetMaid(i);
                    if (maid != null && maid.body0 != null && seen.Add(maid))
                        result.Add(maid);
                }
            }
            catch
            {
                // CharacterMgr may not be fully initialized during very early startup.
            }

            try
            {
                if (StockNpcMaidListField != null)
                {
                    List<Maid> npcMaids = StockNpcMaidListField.GetValue(cm) as List<Maid>;
                    if (npcMaids != null)
                    {
                        for (int i = 0; i < npcMaids.Count; i++)
                        {
                            Maid npc = npcMaids[i];
                            if (npc != null && npc.body0 != null && seen.Add(npc))
                                result.Add(npc);
                        }
                    }
                }
            }
            catch
            {
                // Ignore reflection failure on custom CharacterMgr builds.
            }

            try
            {
                List<Maid> stockMaids = cm.GetStockMaidList();
                if (stockMaids != null)
                {
                    for (int i = 0; i < stockMaids.Count; i++)
                    {
                        Maid maid = stockMaids[i];
                        if (maid != null && maid.body0 != null && maid.body0.goSlot != null && seen.Add(maid))
                            result.Add(maid);
                    }
                }
            }
            catch
            {
                // Ignore if stock list is unavailable.
            }

            return result;
        }

        public static List<Maid> CollectVisibleActiveMaids()
        {
            List<Maid> all = CollectAllLoadedMaids();
            List<Maid> visible = new List<Maid>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                Maid maid = all[i];
                if (maid != null && maid.isActiveAndEnabled && maid.Visible)
                    visible.Add(maid);
            }
            return visible;
        }
    }
}
