using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using YamlDotNet.RepresentationModel;

namespace EnvReporter
{
    [BepInPlugin("com.ctogle.pilgrim", "Pilgrim", "0.6.3")]
    // Soft-dep so BepInEx loads us AFTER ZenItemStands (when present) — otherwise its assembly isn't loaded
    // when our Awake patches run and AccessTools.TypeByName("ZenItemStands.StandInventory") can't resolve.
    [BepInDependency("ZenDragon.ZenItemStands", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        internal static Plugin plugin = null!;
        internal static BepInEx.Logging.ManualLogSource Log = null!;
        internal static EnvScheduler?  Scheduler;
        internal static SE_GuidingWind? GuidingWindSE;
        internal static SE_WaterWalk?   WaterWalkSE;
        internal static SE_Giant?       GiantSE;
        internal static SE_Burden?      BurdenSE;
        internal static SE_LegendaryWeapon? LegendarySE;
        internal static SE_Shield?      ShieldBubbleSE;
        internal static Material?       WardSphereMat;   // cached from SE_Shield Sphere on first use

        // ── Config ──────────────────────────────────────────────────────────
        internal static PilgrimConfig Cfg = PilgrimConfig.Default();

        // Parse a KeyCode name from config, falling back if empty/invalid.
        internal static KeyCode ParseKey(string name, KeyCode fallback) =>
            System.Enum.TryParse<KeyCode>(name, ignoreCase: true, out var k) ? k : fallback;

        // Configured keybinds (all overridable via YAML; defaults chosen to avoid overloading).
        internal static KeyCode CartReleaseKey  => ParseKey(Cfg.Carts.ReleaseKey,        KeyCode.Q);
        internal static KeyCode CartBrakeKey    => ParseKey(Cfg.Carts.BrakeKey,          KeyCode.B);
        internal static KeyCode RelinquishKey   => ParseKey(Cfg.Rituals.RelinquishKey,   KeyCode.Z);
        internal static KeyCode HintToggleKey   => ParseKey(Cfg.Rituals.HintToggleKey,   KeyCode.H);
        internal static KeyCode HintPageKey     => ParseKey(Cfg.Rituals.HintPageKey,     KeyCode.R);

        static bool _cfgDirty = false;
        static FileSystemWatcher? _cfgWatcher;

        internal static string ConfigPath =>
            Path.Combine(Paths.ConfigPath, "Pilgrim.yaml");

        internal static void LoadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    var yaml = new SerializerBuilder()
                        .WithNamingConvention(UnderscoredNamingConvention.Instance)
                        .Build()
                        .Serialize(PilgrimConfig.Default());
                    File.WriteAllText(ConfigPath, yaml);
                    Log.LogInfo($"[Pilgrim] Wrote default config to {ConfigPath}");
                }
                var des = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build();
                string onDisk = File.ReadAllText(ConfigPath);
                Cfg = des.Deserialize<PilgrimConfig>(onDisk);

                // Backfill ritual keys into the in-memory config so a newly-added ritual is usable
                // even before the file is rewritten below.
                var defaults = PilgrimConfig.Default();
                foreach (var (key, val) in defaults.Rituals.Items)
                    if (!Cfg.Rituals.Items.ContainsKey(key)) Cfg.Rituals.Items[key] = val;

                // Generic backfill: if the on-disk YAML is missing ANY key the full config has
                // (new fields added in a later version), rewrite the file with the complete set —
                // preserving the user's existing values — so every field is present and editable.
                var serializer = new SerializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .Build();
                string full = serializer.Serialize(Cfg);
                if (OnDiskMissingKeys(onDisk, full))
                {
                    File.WriteAllText(ConfigPath, full);
                    Log.LogInfo("[Pilgrim] Backfilled missing config keys.");
                }

                Log.LogInfo("[Pilgrim] Config loaded.");
            }
            catch (System.Exception ex)
            {
                Log.LogError($"[Pilgrim] Config load failed: {ex.Message} — using defaults.");
                Cfg = PilgrimConfig.Default();
            }
        }

        // ── Server-authoritative config projection ───────────────────────────────
        // The server pushes its FULL in-memory config to every client, which applies it in memory ONLY —
        // the client's own Pilgrim.yaml on disk is never touched. Clients therefore run the server's exact
        // ritual/boon/cache parameters. Re-broadcast on a server-side hot-reload. (Mirrors PT's PTCfgSync.)
        internal static bool _serverCfgApplied = false;   // a client has taken the server's config this session

        static string SerializeCfg() =>
            new SerializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build().Serialize(Cfg);

        internal static void SendPilgrimCfgToPeer(long peerID)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            var pkg = new ZPackage();
            pkg.Write(SerializeCfg());
            ZRoutedRpc.instance.InvokeRoutedRPC(peerID, "Pilgrim_CfgSync", pkg);
            Log.LogInfo($"[Pilgrim] Sent authoritative config to peer {peerID}.");
        }

        internal static void BroadcastPilgrimCfg()
        {
            var znet = ZNet.instance;
            if (znet == null || !znet.IsServer()) return;
            var peers = znet.GetConnectedPeers();
            if (peers == null) return;
            int n = 0;
            foreach (var p in peers) { if (p == null || p.m_uid == 0) continue; SendPilgrimCfgToPeer(p.m_uid); n++; }
            if (n > 0) Log.LogInfo($"[Pilgrim] Broadcast config to {n} peer(s).");
        }

        // Client receipt: apply the server config in memory; never write the local file.
        internal static void RPC_ReceivePilgrimCfg(ZPackage pkg)
        {
            if (ZNet.instance != null && ZNet.instance.IsServer()) return;   // server is the source, never overrides itself
            if (pkg == null) return;
            try
            {
                string yaml = pkg.ReadString();
                var incoming = new DeserializerBuilder()
                    .WithNamingConvention(UnderscoredNamingConvention.Instance)
                    .IgnoreUnmatchedProperties().Build()
                    .Deserialize<PilgrimConfig>(yaml);
                if (incoming == null) return;
                Cfg = incoming;                 // in-memory only — the client's Pilgrim.yaml is left as-is
                _serverCfgApplied = true;
                Log.LogInfo("[Pilgrim] Applied server-authoritative config (in memory; local file untouched).");
            }
            catch (System.Exception ex) { Log.LogWarning($"[Pilgrim] Failed to apply server config: {ex.Message}"); }
        }

        // True if the on-disk YAML is missing any mapping key present in the full serialized config.
        // Compares key presence only (not values), recursing into nested maps — so user-edited values
        // are never flagged, but newly-added fields are. Dict/sequence contents aren't recursed.
        static bool OnDiskMissingKeys(string onDisk, string full)
        {
            try
            {
                YamlNode? Root(string text)
                {
                    var stream = new YamlStream();
                    using var sr = new StringReader(text);
                    stream.Load(sr);
                    return stream.Documents.Count > 0 ? stream.Documents[0].RootNode : null;
                }
                return !DiskHasAllKeys(Root(onDisk), Root(full));
            }
            catch (System.Exception ex)
            {
                Log.LogWarning($"[Pilgrim] Config backfill check failed: {ex.Message}");
                return false; // don't rewrite on parse trouble
            }
        }

        static bool DiskHasAllKeys(YamlNode? disk, YamlNode? full)
        {
            if (full is YamlMappingNode fm)
            {
                if (!(disk is YamlMappingNode dm)) return false;
                foreach (var kv in fm.Children)
                {
                    if (!dm.Children.TryGetValue(kv.Key, out var diskChild)) return false;
                    if (!DiskHasAllKeys(diskChild, kv.Value)) return false;
                }
            }
            return true;
        }

        // Ritual item accessors — item prefab names come from config
        internal static string SeekFood      => Cfg.Rituals.Items.GetValueOrDefault("seek_altar")?.Item    ?? "RawMeat";
        internal static string HomeFood      => Cfg.Rituals.Items.GetValueOrDefault("seek_bed")?.Item      ?? "Dandelion";
        internal static string FeatherFood   => Cfg.Rituals.Items.GetValueOrDefault("feather_fall")?.Item  ?? "Feathers";
        internal static string TraderFood    => Cfg.Rituals.Items.GetValueOrDefault("seek_trader")?.Item   ?? "Coins";
        internal static string GrowthFood    => Cfg.Rituals.Items.GetValueOrDefault("growth")?.Item        ?? "AncientSeed";
        internal static string PlayerSeekFood => Cfg.Rituals.Items.GetValueOrDefault("seek_player")?.Item  ?? "Flint";
        internal static string KindleFood    => Cfg.Rituals.Items.GetValueOrDefault("kindle")?.Item        ?? "Resin";
        internal static string TameFood     => Cfg.Rituals.Items.GetValueOrDefault("tame_flock")?.Item    ?? "BoneFragments";
        internal static string MeadFood      => Cfg.Rituals.Items.GetValueOrDefault("mead_ripen")?.Item   ?? "Barley";
        internal static string GiantFood        => Cfg.Rituals.Items.GetValueOrDefault("giant")?.Item          ?? "YmirRemains";
        internal static string BurdenFood       => Cfg.Rituals.Items.GetValueOrDefault("burden")?.Item         ?? "RawMeat";
        internal static string WardFood         => Cfg.Rituals.Items.GetValueOrDefault("ward_bubble")?.Item    ?? "Ruby";
        internal static string CampfireWardFood => Cfg.Rituals.Items.GetValueOrDefault("campfire_ward")?.Item ?? "AmberPearl";
        internal static string RepairFood       => Cfg.Rituals.Items.GetValueOrDefault("repair")?.Item         ?? "Coal";
        internal static string TarMoatFood      => Cfg.Rituals.Items.GetValueOrDefault("tar_moat")?.Item       ?? "Obsidian";
        internal static string FireWallFood     => Cfg.Rituals.Items.GetValueOrDefault("fire_wall")?.Item      ?? "FlametalNew";
        internal static string CorpseFood       => Cfg.Rituals.Items.GetValueOrDefault("seek_corpse")?.Item    ?? "Chitin";
        internal static string MistFood         => Cfg.Rituals.Items.GetValueOrDefault("clear_mist")?.Item     ?? "Wisp";
        internal static string WakeHomeFood     => Cfg.Rituals.Items.GetValueOrDefault("wake_home")?.Item      ?? "Thistle";
        internal static string TreeStandFood    => Cfg.Rituals.Items.GetValueOrDefault("tree_stand")?.Item     ?? "FirCone";
        internal static readonly Dictionary<string, string> TreeStandSeeds = new()
        {
            { "FirCone",    "FirTree"    },
            { "PineCone",   "Pinetree_01" },
            { "Acorn",      "Oak1"       },
            { "BeechSeeds", "Beech1"     },
            { "BirchSeeds", "Birch1"     },
        };
        internal static string HuntIngredient(HuntDef def) =>
            Cfg.Rituals.Items.GetValueOrDefault(def.Key)?.Item ?? def.DefaultIngredient;
        internal static string? LegendaryIngredientMatch(string prefab)
        {
            foreach (var def in LegendaryDefs)
                if (prefab == (Cfg.Rituals.Items.GetValueOrDefault(def.Key)?.Item ?? def.DefaultIngredient))
                    return def.Key;
            return null;
        }
        // Wildcards: Trophy* → dungeon seek, Mushroom* → restore power
        // (prefix matching stays hardcoded; hover text and messages come from config)

        // Seek target override — when set, SE_GuidingWind tracks this position instead of next boss altar
        internal static Vector3? SeekOverrideTarget = null;
        // Cached boss altar position from server RPC — used by SE_GuidingWind wind refresh
        internal static Vector3? BossSeekTarget = null;

        // ── Pilgrim's Cache (portable metal crate) ──────────────────────────────
        internal const string CratePrefabName = "PilgrimCrate";
        internal const string CrateDataKey    = "pilgrim_crate";
        // Fixed player-level key (one cache per player). The old id-based key relied on m_crafterName, but
        // ItemData.Save only persists m_crafterName when m_crafterID != 0 — which we never set — so the id was
        // dropped on relog and the mirror orphaned. A fixed key always matches; player.m_customData reliably
        // persists (vanilla player data; survives with or without ServerCharacters).
        internal const string CrateContentsKey = "pilgrim_crate_contents";

        internal static void WriteCrate(Player player, ItemDrop.ItemData item, string b64)
        {
            item.m_customData[CrateDataKey] = b64;          // travels with the item (ItemDrop ZDO / inventory)
            player.m_customData[CrateContentsKey] = b64;    // durable personal mirror (fixed key, always matches)
        }

        internal static string? ReadCrate(Player player, ItemDrop.ItemData item)
        {
            if (item.m_customData.TryGetValue(CrateDataKey, out var b64) && !string.IsNullOrEmpty(b64))
                return b64;
            player.m_customData.TryGetValue(CrateContentsKey, out var fallback);
            return fallback;
        }
        internal static readonly string[] CrateMetals =
            { "Copper", "Tin", "Bronze", "Iron", "Silver", "BlackMetal", "Flametal", "Coins" }; // legacy — filter now uses ItemType.Material
        internal static GameObject?        _cratePrefabGo;
        internal static bool               _suppressZNetViewAwake  = false;
        internal static bool               _suppressContainerAwake = false;
        internal static ItemDrop.ItemData? _crateItem;
        internal static Inventory?        _crateInventory;
        internal static Container?        _fakeCrateContainer;
        internal static GameObject?       _fakeCrateGo;
        internal static bool              _closingCrateUI = false;
        internal static bool              _crateUIOpen    = false;
        internal static bool              _openingCrateUI = false;
        internal static bool              _hidingInventory = false;
        internal static Container?        _previousContainer = null;
        internal static bool              _suppressSpawnSet  = false;
        internal static Recipe?                _crateRecipe         = null;
        internal static Piece.Requirement[]?  _crateCraftResources = null;

        // Index = target quality (2–5). Craft (Q1) handled by recipe ingredients directly.
        internal static readonly (string prefab, int amount)[] CrateUpgrades =
        {
            ("",           0), // [0] unused
            ("",           0), // [1] Q1 craft — handled by recipe
            ("Bronze",     5), // [2] Q1→Q2  factor=1 → amountPerLevel=5
            ("Iron",       4), // [3] Q2→Q3  factor=2 → amountPerLevel=2
            ("Silver",     6), // [4] Q3→Q4  factor=3 → amountPerLevel=2
            ("BlackMetal", 8), // [5] Q4→Q5  factor=4 → amountPerLevel=2
        };

        internal static string CrateMetalSeenKey(string prefab) => $"pilgrim_metal_{prefab.ToLower()}";
        internal static bool   IsCrateMetalSeen(Player p, string prefab) =>
            p.m_customData.ContainsKey(CrateMetalSeenKey(prefab));

        internal static ItemDrop.ItemData? FindCacheItem(Player player) =>
            player?.GetInventory().GetAllItems().FirstOrDefault(i => i.m_shared.m_name == "Pilgrim's Cache");

        // Closed-UI read cache: avoid deserializing every frame
        static Inventory? _closedCrateInvCache;
        static string?    _closedCrateInvCacheKey; // b64 string it was built from

        // Returns the live cache inventory (UI open) or a deserialized read-cache (UI closed).
        internal static Inventory? GetCrateInvForRead(Player player)
        {
            if (_crateInventory != null) return _crateInventory;
            var cacheItem = FindCacheItem(player);
            if (cacheItem == null) { _closedCrateInvCache = null; _closedCrateInvCacheKey = null; return null; }
            var b64 = ReadCrate(player, cacheItem);
            if (_closedCrateInvCache != null && _closedCrateInvCacheKey == b64)
                return _closedCrateInvCache;
            var inv = new Inventory("tmp", null, 6, cacheItem.m_quality * 2);
            DeserializeCrate(inv, b64);
            _closedCrateInvCache    = inv;
            _closedCrateInvCacheKey = b64;
            return inv;
        }

        // Serialize a temp inventory back to player customData (no-op when UI is open).
        internal static void SaveCrateInvIfClosed(Player player, Inventory inv)
        {
            if (_crateInventory != null) return; // live inventory — SaveAndCloseCrateUI handles it
            var cacheItem = FindCacheItem(player);
            if (cacheItem == null) return;
            var newB64 = SerializeCrate(inv);
            WriteCrate(player, cacheItem, newB64);
            _closedCrateInvCache    = inv;
            _closedCrateInvCacheKey = newB64;
            float w = inv.GetAllItems().Sum(i => i.m_stack * i.m_shared.m_weight);
            cacheItem.m_customData["pilgrim_crate_weight"] =
                w.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static string SerializeCrate(Inventory inv)
        {
            var pkg   = new ZPackage();
            var items = inv.GetAllItems();
            pkg.Write(-1);            // 0.6.1 format marker (old format wrote count>=0 here first)
            pkg.Write(2);             // version
            pkg.Write(items.Count);
            foreach (var it in items)
            {
                pkg.Write(ItemUtil.PrefabName(it));
                pkg.Write(it.m_stack);
                pkg.Write(it.m_quality);
                pkg.Write(it.m_gridPos.x);
                pkg.Write(it.m_gridPos.y);
                // 0.6.1: preserve full item fidelity so caching no longer wipes stylization/etc.
                pkg.Write(it.m_variant);
                pkg.Write(it.m_durability);
                pkg.Write(it.m_crafterName ?? "");
                var cd = it.m_customData;
                pkg.Write(cd != null ? cd.Count : 0);
                if (cd != null) foreach (var kv in cd) { pkg.Write(kv.Key); pkg.Write(kv.Value); }
            }
            return System.Convert.ToBase64String(pkg.GetArray());
        }

        internal static void DeserializeCrate(Inventory inv, string? b64)
        {
            if (string.IsNullOrEmpty(b64)) return;
            try
            {
                var pkg  = new ZPackage(System.Convert.FromBase64String(b64));
                int cols  = inv.GetWidth();
                int rows  = inv.GetHeight();
                int first = pkg.ReadInt();
                bool v2   = first == -1;            // 0.6.1 format (old blobs start with count>=0)
                if (v2) pkg.ReadInt();              // version (unused for now)
                int count = v2 ? pkg.ReadInt() : first;
                for (int i = 0; i < count; i++)
                {
                    string name  = pkg.ReadString();
                    int    stack = pkg.ReadInt();
                    int    qual  = pkg.ReadInt();
                    int    gx    = Mathf.Clamp(pkg.ReadInt(), 0, cols - 1);
                    int    gy    = Mathf.Clamp(pkg.ReadInt(), 0, rows - 1);
                    int    variant = 0; float dur = 0f; string crafter = "";
                    var    cdata = new System.Collections.Generic.Dictionary<string, string>();
                    if (v2)
                    {
                        variant = pkg.ReadInt();
                        dur     = pkg.ReadSingle();
                        crafter = pkg.ReadString();
                        int cdn = pkg.ReadInt();
                        for (int k = 0; k < cdn; k++) { var kk = pkg.ReadString(); var vv = pkg.ReadString(); cdata[kk] = vv; }
                    }
                    if (!string.IsNullOrEmpty(name) && stack > 0)
                    {
                        var added = inv.AddItem(name, stack, qual, variant, 0L, crafter, false);
                        if (added != null)
                        {
                            added.m_gridPos = new Vector2i(gx, gy);
                            if (v2)
                            {
                                added.m_durability = dur;
                                if (cdata.Count > 0) added.m_customData = cdata;   // restores stylization etc.
                            }
                        }
                    }
                }
            }
            catch (System.Exception ex) { Log.LogWarning($"[Pilgrim] Crate deserialize failed: {ex.Message}"); }
        }

        internal static void RegisterCrateItem(ObjectDB db)
        {
            // Guard against double-registration using m_items directly (hash lookup unreliable mid-init)
            if (db.m_items.Any(g => g != null && g.name == CratePrefabName)) return;
            var template = db.GetItemPrefab("Coins");
            if (template == null) { Log.LogWarning("[Pilgrim] Crate: Coins template not found"); return; }

            // Suppress ZNetView.Awake so the prefab clone never registers as a live instance.
            // Without this, ZNetScene.OnDestroy would Destroy our go via m_instances cleanup.
            _suppressZNetViewAwake = true;
            var go = Object.Instantiate(template);
            _suppressZNetViewAwake = false;
            go.name = CratePrefabName;
            Object.DontDestroyOnLoad(go);
            _cratePrefabGo = go;

            var drop = go.GetComponent<ItemDrop>();
            drop.m_itemData.m_shared.m_name         = "Pilgrim's Cache";
            drop.m_itemData.m_shared.m_description  = "Holds a little bit of everything. Right-click to open.";
            drop.m_itemData.m_shared.m_weight       = 5f;
            drop.m_itemData.m_shared.m_maxStackSize = 1;
            drop.m_itemData.m_shared.m_value        = 0;
            drop.m_itemData.m_shared.m_itemType     = ItemDrop.ItemData.ItemType.Material;
            drop.m_itemData.m_shared.m_maxQuality   = 5;
            drop.m_itemData.m_dropPrefab            = go;
            drop.m_autoPickup                       = false;

            db.m_items.Add(go);

            // Update private hash dictionaries directly (no public method for this)
            var rf = BindingFlags.Instance | BindingFlags.NonPublic;
            if (typeof(ObjectDB).GetField("m_itemByHash", rf)?.GetValue(db) is Dictionary<int, GameObject> byHash)
                byHash[go.name.GetStableHashCode()] = go;
            if (typeof(ObjectDB).GetField("m_itemByData", rf)?.GetValue(db)
                    is Dictionary<ItemDrop.ItemData.SharedData, GameObject> byData)
                byData[drop.m_itemData.m_shared] = go;

            AddCrateToZNetScene(go);
            Log.LogInfo("[Pilgrim] Registered PilgrimCrate");
        }

        internal static void RegisterCrateRecipe(ObjectDB db, ZNetScene zns)
        {
            if (!(Cfg?.Cache?.Enabled ?? true)) return;

            // Step 1: create recipe in ObjectDB (no station yet — ZNetScene may not exist)
            if (db != null && !db.m_recipes.Any(r => r != null && r.name == "Recipe_PilgrimCrate"))
            {
                var crateItem = _cratePrefabGo?.GetComponent<ItemDrop>();
                if (crateItem == null) { Log.LogWarning("[Pilgrim] Recipe: _cratePrefabGo null"); return; }

                ItemDrop Res(string name) {
                    var r = db.GetItemPrefab(name)?.GetComponent<ItemDrop>();
                    if (r == null) Log.LogWarning($"[Pilgrim] Recipe: ingredient '{name}' not found");
                    return r;
                }

                var recipe = ScriptableObject.CreateInstance<Recipe>();
                recipe.name              = "Recipe_PilgrimCrate";
                recipe.m_item            = crateItem;
                recipe.m_amount          = 1;
                recipe.m_minStationLevel = 1;
                recipe.m_craftingStation = null; // assigned in step 2
                recipe.m_resources = new Piece.Requirement[]
                {
                    new Piece.Requirement { m_resItem = Res("Copper"),        m_amount = 10, m_amountPerLevel = 0 },
                    new Piece.Requirement { m_resItem = Res("LeatherScraps"), m_amount = 6,  m_amountPerLevel = 0 },
                };

                _crateRecipe         = recipe;
                _crateCraftResources = recipe.m_resources;
                db.m_recipes.Add(recipe);
                Log.LogInfo("[Pilgrim] Registered Recipe_PilgrimCrate");
            }

            // Step 2: assign forge station once ZNetScene is available
            if (zns != null && _crateRecipe != null && _crateRecipe.m_craftingStation == null)
            {
                var station = zns.GetPrefab("forge")?.GetComponent<CraftingStation>();
                _crateRecipe.m_craftingStation = station;
                Log.LogInfo($"[Pilgrim] Recipe: forge station={station != null}");
            }
        }

        internal static void AddCrateToZNetScene(GameObject go)
        {
            var zns = ZNetScene.instance;
            if (zns == null) return;
            var rf = BindingFlags.Instance | BindingFlags.NonPublic;
            if (typeof(ZNetScene).GetField("m_namedPrefabs", rf)?.GetValue(zns) is Dictionary<int, GameObject> named)
                named[go.name.GetStableHashCode()] = go;
            if (!zns.m_prefabs.Contains(go))
                zns.m_prefabs.Add(go);
            SetupCrateVisuals(zns, go);
        }

        internal static void SetupCrateVisuals(ZNetScene zns, GameObject go)
        {
            var source = zns.GetPrefab("piece_chest_barrel");
            if (source == null) { Log.LogWarning("[Pilgrim] piece_chest_barrel prefab not found"); return; }

            var drop        = go.GetComponent<ItemDrop>();
            var srcFilter   = source.GetComponentInChildren<MeshFilter>();
            var dstFilter   = go.GetComponentInChildren<MeshFilter>();
            var dstRenderer = go.GetComponentInChildren<MeshRenderer>();
            var srcRenderer = source.GetComponentInChildren<MeshRenderer>();

            Sprite icon = source.GetComponent<Piece>()?.m_icon;
            if (icon != null)
                drop.m_itemData.m_shared.m_icons = new Sprite[] { icon };

            if (srcFilter != null && dstFilter != null)
                dstFilter.sharedMesh = srcFilter.sharedMesh;
            if (srcRenderer != null && dstRenderer != null)
                dstRenderer.sharedMaterials = srcRenderer.sharedMaterials;

            if (dstRenderer != null)
                dstRenderer.transform.localScale = Vector3.one * 0.5f;

            // Replace Coins collider with one that matches barrel shape
            foreach (var col in go.GetComponentsInChildren<Collider>())
                Object.Destroy(col);
            var cap = go.AddComponent<CapsuleCollider>();
            cap.radius = 0.22f;
            cap.height = 0.42f;
            cap.center = new Vector3(0f, 0.21f, 0f);

            // Keep the barrel upright when dropped — freeze X/Z rotation, add drag
            var rb = go.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.constraints = RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
                rb.angularDamping = 10f;
                rb.mass = 5f;
            }
        }


        internal static void OpenCrateUI(Player player, ItemDrop.ItemData item)
        {
            var gui = InventoryGui.instance;
            if (gui == null) return;

            // 2 rows per quality level, 6 wide: Q1=12, Q2=24, Q3=36, Q4=48, Q5=60
            int cols = 6;
            int rows = item.m_quality * 2;
            var inv = new Inventory("Pilgrim's Cache", null, cols, rows);
            DeserializeCrate(inv, ReadCrate(player, item));

            // Create a local-only Container — Awake suppressed via flag
            if (_fakeCrateGo != null) Object.Destroy(_fakeCrateGo);
            _fakeCrateGo = new GameObject("PilgrimCrateContainer");
            _fakeCrateGo.AddComponent<PilgrimCrateMarker>();
            _fakeCrateGo.transform.position = player.transform.position;
            Object.DontDestroyOnLoad(_fakeCrateGo);

            // Attach a ZNetView with Awake suppressed (never creates a ZDO, never
            // registers on the network). Both vanilla Container.SetInUse and
            // AzuAutoStore's SetInUse prefix call m_nview.IsOwner() unguarded — with
            // a null m_nview that NREs on every open/close. A ZNetView with a null
            // ZDO makes IsOwner() return false safely instead of throwing.
            _suppressZNetViewAwake = true;
            var fakeNview = _fakeCrateGo.AddComponent<ZNetView>();
            _suppressZNetViewAwake = false;

            _suppressContainerAwake = true;
            _fakeCrateContainer = _fakeCrateGo.AddComponent<Container>();
            _suppressContainerAwake = false;

            // Awake was suppressed, so wire the container's m_nview manually
            typeof(Container)
                .GetField("m_nview", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(_fakeCrateContainer, fakeNview);

            // Awake was suppressed, so set m_inventory manually
            typeof(Container)
                .GetField("m_inventory", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(_fakeCrateContainer, inv);

            _crateItem      = item;
            _crateInventory = inv;
            _crateUIOpen    = true;

            // Keep pilgrim_crate_weight current as items move in/out so GetTotalWeight stays accurate
            inv.m_onChanged += () =>
            {
                if (_crateItem == null || _crateInventory == null) return;
                float w = _crateInventory.GetAllItems().Sum(i => i.m_stack * i.m_shared.m_weight);
                _crateItem.m_customData["pilgrim_crate_weight"] =
                    w.ToString(System.Globalization.CultureInfo.InvariantCulture);
            };

            gui.Show(_fakeCrateContainer);
        }

        internal static void SaveAndCloseCrateUI()
        {
            if (_closingCrateUI) return;
            _closingCrateUI = true;
            bool wasCrateOpen = _crateUIOpen;
            if (_crateInventory != null && Player.m_localPlayer != null)
            {
                var liveItem = _crateItem;
                if (liveItem != null)
                {
                    WriteCrate(Player.m_localPlayer, liveItem, SerializeCrate(_crateInventory));
                    float w = _crateInventory.GetAllItems().Sum(i => i.m_stack * i.m_shared.m_weight);
                    liveItem.m_customData["pilgrim_crate_weight"] =
                        w.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            _crateItem      = null;
            _crateInventory = null;
            // CloseContainer finalises the fake container in the GUI, but must be skipped
            // when we're called from InventoryGui.Hide — CloseContainer re-shows the
            // inventory panel, which causes the player to need a second Esc to close.
            var gui = InventoryGui.instance;
            if (gui != null && !_hidingInventory)
                typeof(InventoryGui)
                    .GetMethod("CloseContainer", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.Invoke(gui, null);
            _crateUIOpen        = false;
            _fakeCrateContainer = null;
            if (_fakeCrateGo != null) { Object.Destroy(_fakeCrateGo); _fakeCrateGo = null; }

            // Restore previous container UI only if the cache was actually open over one
            var prev = _previousContainer;
            _previousContainer = null;
            if (wasCrateOpen && prev != null && prev)
            {
                _openingCrateUI = true;
                InventoryGui.instance?.Show(prev);
                _openingCrateUI = false;
            }

            _closingCrateUI = false;
        }

        // ── Ritual discovery ────────────────────────────────────────────────────
        internal static bool IsRitualKnown(Player player, string key) =>
            player.m_customData.ContainsKey($"ath_known_{key}");

        internal static void RecordRitualUse(Player player, string key)
        {
            var dataKey = $"ath_uses_{key}";
            int count = player.m_customData.TryGetValue(dataKey, out var s) && int.TryParse(s, out var n) ? n : 0;
            player.m_customData[dataKey] = (count + 1).ToString();
        }

        internal static Player? DiscoveryReadyFor;   // the local player whose OnSpawned has run

        // Item → prefab name; falls back to ObjectDB by shared name when m_dropPrefab is null
        // (common for items generated into loot chests).
        internal static string ResolveItemPrefab(ItemDrop.ItemData item)
        {
            string prefab = item?.m_dropPrefab?.name ?? "";
            if (!string.IsNullOrEmpty(prefab) || item?.m_shared == null) return prefab;
            string shared = item.m_shared.m_name ?? "";
            if (_prefabByShared.TryGetValue(shared, out var cached)) return cached;
            var match = ObjectDB.instance?.m_items?.Find(
                go => go.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == shared);
            prefab = match?.name ?? "";
            if (ObjectDB.instance != null) _prefabByShared[shared] = prefab;
            return prefab;
        }
        static readonly Dictionary<string, string> _prefabByShared = new Dictionary<string, string>();

        // Learn any not-yet-known ritual this prefab teaches, and mark it seen for the cache.
        internal static void DiscoverItem(Player player, string prefab)
        {
            foreach (var (match, isPrefix, key, display) in RitualItemMap)
            {
                bool matches = isPrefix ? prefab.StartsWith(match) : prefab == match;
                if (!matches) continue;
                if (!Cfg.Rituals.Items.TryGetValue(key, out var r) || !r.Enabled) continue;
                if (IsRitualKnown(player, key)) continue;
                LearnRitual(player, key, display);
            }
            string seen = CrateMetalSeenKey(prefab);
            if (!player.m_customData.ContainsKey(seen)) player.m_customData[seen] = "1";
        }

        internal static void LearnRitual(Player player, string key, string itemDisplayName)
        {
            if (IsRitualKnown(player, key)) return;
            player.m_customData[$"ath_known_{key}"] = "1";
            // Known-ness tracks the OFFERING (key), but the discovery message must describe what the
            // offering actually DOES — i.e. σ(key)'s effect, not the un-remapped one.
            var sigma = RitualPermutation();
            string effectKey = sigma.TryGetValue(key, out var ek) ? ek : key;
            if (!Cfg.Rituals.Items.TryGetValue(effectKey, out var r)) return;
            player.Message(MessageHud.MessageType.TopLeft,
                $"<color=orange>Ritual discovered:</color> {r.HoverText}");
            var centerMsg = $"<color=orange>Ritual discovered</color>\n{r.HoverText}\nOffer <color=yellow>{itemDisplayName}</color> at a burning campfire.";
            DiscoveryMessageQueue.Enqueue(centerMsg);
        }

        // ── Ritual remap (randomized item↔effect mapping) ────────────────────────
        // σ is a permutation over the DISTINCT ritual keys. An offering still resolves
        // item→key via RitualItemMap first, then σ(key) picks which effect fires — so the
        // four multi-ingredient keys (tree_stand, seek_dungeon, restore_power, bountiful)
        // need no special-casing. σ is derived deterministically from worldUID ^ generation,
        // so every client computes the same mapping; only the generation int needs replicating.
        //
        // MASTER SWITCH is Cfg.Rituals.RandomizeMapping (default off → σ identity → zero behavior
        // change). When ON, a fresh world is already randomized from its seed (generation 0);
        // pilgrim_shuffle_ritual_map increments the generation to reroll.
        internal const string RitualGenPlayerKey = "ath_ritual_gen";         // per-player stamp of the gen they learned under
        internal const int    RitualGenIdentity  = -1;                       // sentinel: default (un-randomized) mapping

        // Authoritative in-memory generation used by σ. On the server it is loaded from the sidecar
        // file; on clients it is supplied by the server via the Pilgrim_RitualGen / Pilgrim_RitualForget RPCs.
        internal static int RitualGeneration;

        // Distinct ritual keys in RitualItemMap order (the permutation domain).
        internal static System.Collections.Generic.List<string> RitualKeys()
        {
            var seen = new System.Collections.Generic.HashSet<string>();
            var keys = new System.Collections.Generic.List<string>();
            foreach (var (_, _, key, _) in RitualItemMap)
                if (seen.Add(key)) keys.Add(key);
            return keys;
        }

        // Deterministic seed for σ. Ties the mapping to the world so a seed reproduces it.
        static int RitualShuffleSeed()
        {
            long worldUid = ZNet.instance != null ? ZNet.instance.GetWorldUID() : 0L;
            return unchecked((int)(worldUid ^ ((long)RitualGeneration * 0x9E3779B1L)));
        }

        // σ: ingredient key → effect key. Identity when the feature is disabled. The permutation
        // domain is the ENABLED rituals only, so a disabled ritual neither provides nor receives an
        // effect slot — every offering maps to an enabled effect.
        internal static System.Collections.Generic.Dictionary<string, string> RitualPermutation()
        {
            var items = Cfg.Rituals.Items;
            var keys = RitualKeys();
            keys.RemoveAll(k => !(items.TryGetValue(k, out var r) && r.Enabled));
            var map = new System.Collections.Generic.Dictionary<string, string>(keys.Count);
            // Identity when the feature is off, or when reset to the default mapping (generation < 0).
            if (!Cfg.Rituals.RandomizeMapping || RitualGeneration < 0) { foreach (var k in keys) map[k] = k; return map; }
            var shuffled = new System.Collections.Generic.List<string>(keys);
            var rng = new System.Random(RitualShuffleSeed());
            for (int i = shuffled.Count - 1; i > 0; i--)   // Fisher–Yates
            {
                int j = rng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }
            for (int i = 0; i < keys.Count; i++) map[keys[i]] = shuffled[i];
            return map;
        }

        // ── Generation persistence (stored IN THE WORLD FILE) ─────────────────────────────
        // The generation lives as a single global key "pilgrim_ritual_gen <n>" (lowercase; the
        // value form of ZoneSystem's global keys). GlobalKeyAdd does NOT save non-enum keys to the
        // saved set, so for persistence we also write the line into World.m_startingGlobalKeys —
        // the list ZNet.World serializes to the .db and replays through SetStartingGlobalKeys on
        // load. The runtime SetGlobalKey call replicates it to connected clients immediately; on a
        // fresh join clients receive it through the normal global-key sync. Clients never persist.
        internal const string RitualGenKey = "pilgrim_ritual_gen";   // must be lowercase (keys are lowercased)

        internal static int ReadRitualGeneration()
        {
            var zs = ZoneSystem.instance;
            if (zs != null && zs.GetGlobalKey(RitualGenKey, out var val) && int.TryParse(val, out var n)) return n;
            return 0;
        }

        // Server-only: persist in the world file + replicate the new generation to clients.
        internal static void WriteRitualGeneration(int gen)
        {
            var zs = ZoneSystem.instance;
            if (zs == null) return;
            zs.SetGlobalKey($"{RitualGenKey} {gen}");        // runtime value + replicate to peers
            var world = ZNet.World;                          // persist in the saved world file
            if (world != null)
            {
                world.m_startingGlobalKeys.RemoveAll(k =>
                {
                    var low = k.ToLower();
                    return low == RitualGenKey || low.StartsWith(RitualGenKey + " ");
                });
                world.m_startingGlobalKeys.Add($"{RitualGenKey} {gen}");
                world.m_startingKeysChanged = true;
            }
        }

        // Silently (re)learn the ritual of every enabled ritual ingredient the player is carrying.
        // This is the "holding it = knowing it" path — used by the on-spawn backfill and, when
        // AutoRelearn is on, immediately after a reshuffle so held rituals come back under the new σ.
        internal static void BackfillRitualsFromInventory(Player player)
        {
            var inv = player?.GetInventory();
            if (inv == null) return;
            foreach (var invItem in inv.GetAllItems())
            {
                string prefab = invItem.m_dropPrefab?.name ?? "";
                if (string.IsNullOrEmpty(prefab))
                {
                    var go = ObjectDB.instance?.m_items?.Find(
                        g => g.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == invItem.m_shared?.m_name);
                    prefab = go?.name ?? "";
                }
                if (string.IsNullOrEmpty(prefab)) continue;
                foreach (var (match, isPrefix, key, _) in RitualItemMap)
                {
                    if (IsRitualKnown(player, key)) continue;
                    if (!Cfg.Rituals.Items.TryGetValue(key, out var r) || !r.Enabled) continue;
                    bool matches = isPrefix ? prefab.StartsWith(match) : prefab == match;
                    if (matches) player.m_customData[$"ath_known_{key}"] = "1"; // silent — no toast
                }
            }
        }

        // Wipe this player's discovered rituals and stamp them to the current generation. When
        // AutoRelearn is on, held ingredients immediately re-teach their (now remapped) rituals.
        internal static void ForgetAllRituals(Player player, bool showMessage)
        {
            if (player == null) return;
            foreach (var (_, _, key, _) in RitualItemMap)
                player.m_customData.Remove($"ath_known_{key}");
            player.m_customData[RitualGenPlayerKey] = RitualGeneration.ToString();
            if (showMessage)
                player.Message(MessageHud.MessageType.Center,
                    "Your knowledge of the rituals wanes like the moon.");
            if (Cfg.Rituals.AutoRelearn) BackfillRitualsFromInventory(player);
        }

        // Forget-on-join: if the player's stamp lags the world generation (e.g. they were offline
        // during a reshuffle), scatter their memory. A fresh/unstamped character is just stamped.
        internal static void SyncRitualMemory(Player player)
        {
            if (player == null) return;
            string cur = RitualGeneration.ToString();
            if (!player.m_customData.TryGetValue(RitualGenPlayerKey, out var stamp))
            { player.m_customData[RitualGenPlayerKey] = cur; return; }
            if (stamp == cur) return;
            ForgetAllRituals(player, showMessage: true);
        }

        // Resolve an offered item prefab to the ritual key it maps to (prefix-aware), or null.
        internal static string? ResolveIngredientKey(string prefab)
        {
            foreach (var (match, isPrefix, key, _) in RitualItemMap)
                if (isPrefix ? prefab.StartsWith(match) : prefab == match) return key;
            return null;
        }

        // The canonical offering prefab for an effect key — the first RitualItemMap entry's match
        // string. The dispatch in UseHotbarItemPatch keys off exactly these prefabs, so substituting
        // this lets a remapped offering fire the target effect through the existing branches.
        internal static string? CanonicalIngredient(string effectKey)
        {
            foreach (var (match, _, key, _) in RitualItemMap)
                if (key == effectKey) return match;
            return null;
        }

        // (prefab, isPrefix, ritualKey, displayName) — order matters for wildcard checks
        internal static readonly (string Match, bool Prefix, string Key, string Display)[] RitualItemMap =
        {
            ("BjornMeat",     false, "seek_altar",     "Bear Meat"),
            ("Dandelion",     false, "seek_bed",       "Dandelion"),
            ("Thistle",       false, "wake_home",      "Thistle"),
            ("Coins",         false, "seek_trader",    "Coins"),
            ("Trophy",        true,  "seek_dungeon",   "Trophy"),
            ("Flint",         false, "seek_player",    "Flint"),
            ("Mushroom",      true,  "restore_power",  "Mushroom"),
            ("Feathers",      false, "feather_fall",   "Feathers"),
            ("GreydwarfEye",  false, "clear_skies",    "Greydwarf Eye"),
            ("Stone",         false, "water_walk",     "Stone"),
            ("AncientSeed",   false, "growth",         "Ancient Seed"),
            ("FirCone",       false, "tree_stand",     "Tree Seeds"),
            ("PineCone",      false, "tree_stand",     "a tree seed"),
            ("Acorn",         false, "tree_stand",     "a tree seed"),
            ("BeechSeeds",    false, "tree_stand",     "a tree seed"),
            ("BirchSeeds",    false, "tree_stand",     "a tree seed"),
            ("WitheredBone",  false, "rock_stand",     "Withered Bone"),
            ("Entrails",      false, "prime",          "Entrails"),
            ("BoneFragments", false, "tame_flock",     "Bone Fragments"),
            ("Barley",        false, "mead_ripen",     "Barley"),
            ("Resin",         false, "kindle",         "Resin"),
            ("Coal",          false, "repair",         "Coal"),
            ("YmirRemains",   false, "giant",          "Ymir Flesh"),
            ("Fish",          true,  "bountiful",      "Fish"),
            ("RawMeat",       false, "burden",         "Boar Meat"),
            ("Amber",         false, "ward_bubble",    "Amber"),
            ("AmberPearl",    false, "campfire_ward",  "Amber Pearl"),
            ("Obsidian",      false, "tar_moat",       "Obsidian"),
            ("Chitin",        false, "seek_corpse",    "Chitin"),
            ("Wisp",          false, "clear_mist",     "Wisp"),
            ("Ruby",          false, "fire_wall",      "Ruby"),
            ("DeerHide",      false, "seek_deer",        "Deer Hide"),
            ("LeatherScraps", false, "seek_boar",        "Leather Scraps"),
            ("BjornHide",     false, "seek_bear",        "Bear Hide"),
            ("TrollHide",     false, "seek_troll",       "Troll Hide"),
            ("Root",          false, "seek_abomination", "Root"),
            ("SerpentScale",  false, "seek_serpent",     "Serpent Scale"),
            ("WolfPelt",      false, "seek_wolf",        "Wolf Pelt"),
            ("LoxPelt",       false, "seek_lox",         "Lox Pelt"),
            ("HareMeat",      false, "seek_misthare",    "Hare Meat"),
            ("AskHide",       false, "seek_asksvin",     "Asksvin Hide"),
            ("SurtlingCore",  false, "flaming_sword",  "Surtling Core"),
            ("Ooze",          false, "jotun_bane",     "Ooze"),
            ("Copper",        false, "krom",           "Copper"),
            ("Iron",          false, "slayer",         "Iron"),
            ("Bloodbag",      false, "skull_splittur", "Blood Bag"),
            ("Tin",           false, "himminafl",      "Tin"),
            ("Crystal",       false, "mistwalker",     "Crystal"),
        };

        internal struct LegendaryDef
        {
            public string Key;
            public string Prefab;
            public string DefaultIngredient;
            public Skills.SkillType SkillType;
            public string SkillLabel;
            public string DefaultActivateMsg;
            public string DefaultDeactivateMsg;
        }

        internal struct HuntDef
        {
            public string            Key;
            public string            Prefab;
            public string            DefaultIngredient;
            public Heightmap.Biome   Biome;
            public float             Scale;
            public string            DefaultHoverText;
            public string            DefaultMessage;
            public float             DefaultDistance;
        }

        internal static readonly HuntDef[] HuntDefs =
        {
            new HuntDef { Key="seek_deer",        Prefab="Deer",        DefaultIngredient="DeerHide",      Biome=Heightmap.Biome.Meadows,     Scale=1.8f, DefaultHoverText="Hunt the deer",        DefaultMessage="He thinks he's alone.",                   DefaultDistance=150f },
            new HuntDef { Key="seek_boar",        Prefab="Boar",        DefaultIngredient="LeatherScraps", Biome=Heightmap.Biome.Meadows,     Scale=1.8f, DefaultHoverText="Hunt the boar",        DefaultMessage="The boar roots nearby.",                   DefaultDistance=150f },
            new HuntDef { Key="seek_bear",        Prefab="Bjorn",       DefaultIngredient="BjornHide",      Biome=Heightmap.Biome.BlackForest, Scale=1.8f, DefaultHoverText="Hunt the bear",        DefaultMessage="A great shadow waits in the trees.",       DefaultDistance=150f },
            new HuntDef { Key="seek_troll",       Prefab="Troll",       DefaultIngredient="TrollHide",     Biome=Heightmap.Biome.BlackForest, Scale=1.8f, DefaultHoverText="Hunt the troll",       DefaultMessage="The earth shudders.",                      DefaultDistance=150f },
            new HuntDef { Key="seek_abomination", Prefab="Abomination", DefaultIngredient="Root",          Biome=Heightmap.Biome.Swamp,       Scale=1.8f, DefaultHoverText="Hunt the abomination", DefaultMessage="Something ancient stirs in the roots.",    DefaultDistance=150f },
            new HuntDef { Key="seek_wolf",        Prefab="Wolf",        DefaultIngredient="WolfPelt",      Biome=Heightmap.Biome.Mountain,    Scale=1.8f, DefaultHoverText="Hunt the wolf",        DefaultMessage="The pack circles.",                        DefaultDistance=150f },
            new HuntDef { Key="seek_lox",         Prefab="Lox",         DefaultIngredient="LoxPelt",       Biome=Heightmap.Biome.Plains,      Scale=1.8f, DefaultHoverText="Hunt the lox",         DefaultMessage="The plains tremble beneath it.",           DefaultDistance=150f },
            new HuntDef { Key="seek_misthare",    Prefab="Hare",        DefaultIngredient="HareMeat",      Biome=Heightmap.Biome.Mistlands,   Scale=1.8f, DefaultHoverText="Hunt the hare",        DefaultMessage="It darts through the mist.",               DefaultDistance=150f },
            new HuntDef { Key="seek_asksvin",     Prefab="Asksvin",     DefaultIngredient="AskHide",   Biome=Heightmap.Biome.AshLands,    Scale=1.8f, DefaultHoverText="Hunt the asksvin",     DefaultMessage="Ash and ember — it hungers.",              DefaultDistance=150f },
            new HuntDef { Key="seek_serpent",     Prefab="Serpent",     DefaultIngredient="SerpentScale", Biome=Heightmap.Biome.Ocean,      Scale=1.8f, DefaultHoverText="Hunt the serpent",     DefaultMessage="Something vast stirs beneath the waves.", DefaultDistance=150f },
        };

        internal static readonly LegendaryDef[] LegendaryDefs =
        {
            new LegendaryDef { Key="flaming_sword",  Prefab="SwordIronFire",    DefaultIngredient="SurtlingCore", SkillType=Skills.SkillType.Swords,         SkillLabel="sword",   DefaultActivateMsg="Dyrnwyn answers. Let it burn.",       DefaultDeactivateMsg="The flame fades." },
            new LegendaryDef { Key="jotun_bane",     Prefab="AxeJotunBane",     DefaultIngredient="Ooze",         SkillType=Skills.SkillType.Axes,            SkillLabel="axe",     DefaultActivateMsg="Jotun Bane answers the call.",        DefaultDeactivateMsg="The axe rests." },
            new LegendaryDef { Key="krom",           Prefab="THSwordKrom",      DefaultIngredient="Copper",   SkillType=Skills.SkillType.Swords, SkillLabel="sword", DefaultActivateMsg="Krom rises from the deep.",           DefaultDeactivateMsg="Krom is stilled." },
            new LegendaryDef { Key="slayer",         Prefab="THSwordSlayer",    DefaultIngredient="Iron",     SkillType=Skills.SkillType.Swords, SkillLabel="sword", DefaultActivateMsg="Slayer hungers.",                     DefaultDeactivateMsg="The slayer rests." },
            new LegendaryDef { Key="skull_splittur", Prefab="BattleaxeSkullSplittur", DefaultIngredient="Bloodbag", SkillType=Skills.SkillType.Axes,   SkillLabel="axe",   DefaultActivateMsg="Skull Splittur demands a reckoning.", DefaultDeactivateMsg="The axe is sated." },
            new LegendaryDef { Key="himminafl",      Prefab="AtgeirHimminAfl",  DefaultIngredient="Tin",          SkillType=Skills.SkillType.Polearms,        SkillLabel="polearm", DefaultActivateMsg="Himminafl crackles with thunder.",    DefaultDeactivateMsg="The thunder fades." },
            new LegendaryDef { Key="mistwalker",     Prefab="SwordMistwalker",  DefaultIngredient="Crystal",      SkillType=Skills.SkillType.Swords,          SkillLabel="sword",   DefaultActivateMsg="Mistwalker parts the veil.",          DefaultDeactivateMsg="The mist returns." },
        };

        // Fire types that can trigger rituals, in ascending power order
        internal static readonly string[] CampfirePrefabs = { "fire_pit", "fire_pit_iron", "hearth", "bonfire", "piece_brazier" };

        // Duration multiplier from fire type × comfort level
        internal static float RitualMultiplier(Fireplace fp, Player player)
        {
            string goName = fp.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            // Match longest prefix so fire_pit_iron beats fire_pit
            float fireMult = 1f;
            int bestLen = 0;
            foreach (var kv in Cfg.Rituals.FireMultipliers)
                if (goName.StartsWith(kv.Key) && kv.Key.Length > bestLen)
                    { bestLen = kv.Key.Length; fireMult = kv.Value; }

            float peak = Cfg.Rituals.ComfortPeakMultiplier;
            int comfort = player.GetComfortLevel();
            float comfortMult = 1f + (comfort - 1) * (peak - 1f) / 19f;
            return fireMult * comfortMult;
        }

        internal static string PrimeFood => Cfg?.Rituals?.Items?.GetValueOrDefault("prime")?.Item ?? "Entrails";

        internal static bool IsPrimed(Fireplace fp)
        {
            var zdo = fp.GetComponent<ZNetView>()?.GetZDO();
            if (zdo == null) return false;
            return !string.IsNullOrEmpty(zdo.GetString(PrimeDayKey, ""));
        }

        internal static float PrimeMultiplier(Fireplace fp)
        {
            var cfg = Cfg?.Rituals?.Items?.GetValueOrDefault("prime");
            if (cfg == null || !cfg.Enabled) return 1f;
            var zdo = fp.GetComponent<ZNetView>()?.GetZDO();
            if (zdo == null) return 1f;
            var stored = zdo.GetString(PrimeDayKey, "");
            if (string.IsNullOrEmpty(stored) || !float.TryParse(stored, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float primeDay))
                return 1f;
            float t = Mathf.Max(0f, (float)(ZNet.instance.GetTimeSeconds() / EnvMan.instance.m_dayLengthSec) - primeDay);
            float a = cfg.MultiplierA;
            float b = cfg.MultiplierB;
            return Mathf.Clamp(1f + a * t + b * t * t, 1f, 5f);
        }

        // Global ritual cooldown
        internal static float RitualCooldownRemaining = 0f;
        internal static float RitualCooldownDuration  => Cfg.Rituals.Cooldown;

        // Duration accessors — fall back to hardcoded defaults if config entry missing
        internal static float ClearSkiesDuration => Cfg.Rituals.Items.GetValueOrDefault("clear_skies")?.Duration  ?? 900f;
        internal static float RainDuration        => Cfg.Rituals.Items.GetValueOrDefault("restore_power")?.Duration ?? 600f;
        internal static float WaterWalkDuration   => Cfg.Rituals.Items.GetValueOrDefault("water_walk")?.Duration   ?? 60f;
        internal static float BountifulDuration    => Cfg.Rituals.Items.GetValueOrDefault("bountiful")?.Duration   ?? 60f;
        internal static string BountifulFood       => Cfg.Rituals.Items.GetValueOrDefault("bountiful")?.Item       ?? "FishRaw";
        internal static float SeekEnvDuration     => 60f; // matches SE TTL, not user-facing
        internal static float DungeonEnvDuration  => 60f;
        internal static float HomeEnvDuration     => 60f;

        // Expiry timestamps (Time.time)
        internal static float FeatherRitualExpiry  = 0f;
        internal static bool  FeatherJumpActive    = false;
        internal const  float FeatherJumpMult      = 1.5f;
        internal static float ClearSkiesExpiry     = 0f;
        internal static float RainExpiry           = 0f;
        internal static float GiantRainExpiry      = 0f;
        internal static float WaterWalkExpiry      = 0f;
        internal static float SeekEnvExpiry        = 0f;
        internal static float DungeonEnvExpiry     = 0f;
        internal static float HomeEnvExpiry        = 0f;
        internal static bool  GrowthBlessingActive = false;
        internal static bool  ShowHintsEnabled     = true;
        internal static int   HintPage             = 0;
        internal const  int   HintPageSize         = 15;
        internal static bool  TameBlessingActive   = false;
        internal static bool  MeadBlessingActive   = false;
        internal const  string TreeStandKey        = "ath_tree_stand_positions";
        internal const  string TreeStandPiecesKey  = "ath_tree_stand_pieces";
        internal const  string RockStandKey        = "ath_rock_stand_positions";
        internal const  string RockStandPiecesKey  = "ath_rock_stand_pieces";
        internal const  string PrimeDayKey         = "pilgrim_prime_day";
        internal static float FlamingSwordExpiry     = 0f; // alias kept for expiry-check sites
        internal static float LegendaryExpiry       => FlamingSwordExpiry;
        internal static LegendaryDef _activeLegendaryDef;
        internal static ItemDrop.ItemData? _legendaryActiveItem = null;
        internal static string? _legendaryActivePrefab = null;
        static ItemDrop.ItemData? _legendaryOrigItem   = null;
        internal static float GiantExpiry          = 0f;
        internal static float BountifulExpiry      = 0f;   // 2× harvest drops while active
        internal static float BurdenExpiry         = 0f;
        internal static float ShieldBubbleExpiry   = 0f;
        internal static float CampfireWardExpiry   = 0f;
        internal static Coroutine? ActiveStructureRitual = null;
        internal static System.Action? ActiveStructureRitualCleanup = null;
        internal static GameObject? ActiveCampfireWard     = null;
        internal static Renderer?   ActiveCampfireWardRend = null;
        internal static float GiantTargetScale     = 1f;
        internal const  float GiantCarryBonus      = 300f;
        internal static float BurdenCarryBonus     => Cfg?.Rituals?.Items?.GetValueOrDefault("burden")?.CarryBonus ?? 1000f;
        internal const  float GiantScale           = 3f;
        internal const  float GiantWalkMult        = 1.5f;
        internal const  float GiantRunMult         = 2.5f;
        internal const  float GiantJumpMult        = 1.2f;
        internal static bool  GiantSpeedApplied    = false;
        static HitData.DamageTypes _origUnarmedDmg;
        static short               _origUnarmedTier;
        static float               _origAttackRange;
        static float               _origAttackHeight;
        static float               _origAttackOffset;
        static float               _origAutoPickupRange;
        static float               _origSwimDepth;

        // Boss trophy → guardian power
        internal static readonly Dictionary<string, string> TrophyToPower = new Dictionary<string, string>
        {
            { "TrophyEikthyr",    "GP_Eikthyr"  },
            { "TrophyTheElder",   "GP_TheElder"  },
            { "TrophyBonemass",   "GP_Bonemass"  },
            { "TrophyDragonQueen","GP_Moder"     },
            { "TrophyGoblinKing", "GP_Yagluth"   },
            { "TrophySeekerQueen","GP_Queen"     },
            { "TrophyFader",      "GP_Fader"     },
            // TODO: DeepNorth boss trophy + power — add when content ships
        };

        static readonly System.Random Rng = new System.Random();

        void Awake()
        {
            plugin = this;
            Log = Logger;
            LoadConfig();
            _cfgWatcher = new FileSystemWatcher(Paths.ConfigPath, "Pilgrim.yaml")
            {
                NotifyFilter = NotifyFilters.LastWrite,
                EnableRaisingEvents = true,
            };
            _cfgWatcher.Changed += (_, __) => _cfgDirty = true;
            // Patch per-class so one broken patch (e.g. an API changed by a game update) doesn't
            // abort all the others; log each failure individually.
            var harmony = new Harmony("com.ctogle.pilgrim");
            foreach (var patchType in System.Reflection.Assembly.GetExecutingAssembly().GetTypes())
            {
                try { harmony.CreateClassProcessor(patchType).Patch(); }
                catch (System.Exception ex) { Log.LogError($"[Pilgrim] patch failed for {patchType.Name}: {ex.Message}"); }
            }
            RegisterCommands();
            var go = new GameObject("AthScheduler");
            DontDestroyOnLoad(go);
            Scheduler = go.AddComponent<EnvScheduler>();
            Logger.LogInfo("Pilgrim loaded.");
        }

        // Broadcast a bird formation to all connected clients so everyone sees it.
        internal static void BroadcastBird(Vector3 direction, float speed = 10f)
        {
            Scheduler?.SendBird(direction, speed);
            ZRoutedRpc.instance?.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_SendBird",
                direction, speed);
        }

        // Spawn a VFX prefab at pos on every client (including self).
        internal static void BroadcastVfx(Vector3 pos, string prefabName, float destroyDelay = 4f, Quaternion? rot = null)
        {
            var r = rot ?? Quaternion.identity;
            var prefab = ZNetScene.instance?.GetPrefab(prefabName);
            if (prefab != null)
                SpawnVfxLocal(prefab, pos, r, destroyDelay);
            ZRoutedRpc.instance?.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_SpawnVfx",
                pos, r, prefabName, destroyDelay);
        }

        // Safe local VFX spawn: instantiate inactive so ZNetView.Awake never fires and never
        // registers in m_instances. Without this, Object.Destroy(go, delay) would bypass
        // ZNetScene cleanup and leave a stale ZDO entry → NullRef in RemoveObjects.
        internal static void SpawnVfxLocal(GameObject prefab, Vector3 pos, Quaternion rot, float destroyDelay)
        {
            prefab.SetActive(false);
            var go = UnityEngine.Object.Instantiate(prefab, pos + Vector3.up * 0.5f, rot);  // lift ~1/2m so the ground doesn't occlude it
            prefab.SetActive(true);
            // Destroy all components that call GetComponent<ZNetView> in Awake before activating.
            // NOTE: ZSFX is intentionally NOT stripped — it drives the sound (m_playOnAwake) and
            // does not touch ZNetView in Awake; its only ZNetView use (IsPlayerCreator) is null-safe
            // and defaults to "play" when no nview is present. Stripping it silenced ritual VFX.
            string[] netTypes = { "ZNetView", "ZSyncTransform", "ZSyncAnimation", "TimedDestruction" };
            foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                if (mb != null && System.Array.IndexOf(netTypes, mb.GetType().Name) >= 0)
                    UnityEngine.Object.DestroyImmediate(mb);
            if (((UnityEngine.Object)prefab).name == "fx_fireskeleton_nova") BoonFx.ScaleDensity(go, 2f); // beefier ritual nova
            go.SetActive(true);
            if (destroyDelay > 0f) UnityEngine.Object.Destroy(go, destroyDelay);
        }

        // hierarchy path of a transform, for UI dumps
        static string GoPath(Transform t) { string s = t.name; while ((t = t.parent) != null) s = t.name + "/" + s; return s; }

        // Force a debug environment on every client.
        internal static void BroadcastEnv(string name, string vanillaFallback = "")
        {
            SetDebugEnvSafe(name, vanillaFallback);
            ZRoutedRpc.instance?.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_SetEnv",
                name, vanillaFallback);
        }

        // Broadcast debug wind to every client. intensity < 0 resets to vanilla wind.
        internal static void BroadcastWind(float angle, float intensity)
        {
            ApplyWind(angle, intensity);
            ZRoutedRpc.instance?.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_SetWind",
                angle, intensity);
        }

        internal static void ApplyWind(float angle, float intensity)
        {
            if (EnvMan.instance == null) return;
            if (intensity < 0f) EnvMan.instance.ResetDebugWind();
            else EnvMan.instance.SetDebugWind(angle, intensity);
        }

        void Update()
        {
            if (_cfgDirty)
            {
                _cfgDirty = false;
                bool isClient = ZNet.instance != null && !ZNet.instance.IsServer();
                if (isClient && _serverCfgApplied)
                {
                    // connected to a server → config is server-authoritative; ignore local file edits
                }
                else
                {
                    LoadConfig();
                    if (ZNet.instance != null && ZNet.instance.IsServer()) BroadcastPilgrimCfg();  // re-project on server edit
                }
            }
        }

        void RegisterCommands()
        {
            // ── boon testing ────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_boon_xp", "give boon XP (default 50)", args =>
            {
                var p = Player.m_localPlayer;
                if (p == null || BoonHud.State == null) { args.Context.AddString("no player / boon state"); return; }
                int amt = 50; if (args.Length > 1) int.TryParse(args[1], out amt);
                BoonHud.State.AddXp(amt); BoonHud.State.Save(p); BoonStats.Apply(p, BoonHud.State);
                args.Context.AddString($"+{amt} xp → level {BoonHud.State.Level}, pending {BoonHud.State.Pending}");
            });
            new Terminal.ConsoleCommand("pilgrim_boon_level", "gain N boon levels (default 1)", args =>
            {
                var p = Player.m_localPlayer;
                if (p == null || BoonHud.State == null) { args.Context.AddString("no player / boon state"); return; }
                int n = 1; if (args.Length > 1) int.TryParse(args[1], out n);
                for (int i = 0; i < n; i++)
                    BoonHud.State.AddXp(BoonCfg.NeedForNext(BoonHud.State.Level) - BoonHud.State.Xp);
                BoonHud.State.Save(p); BoonStats.Apply(p, BoonHud.State);
                // (VFX fires from BoonHud's per-frame level-up detection — don't double-spawn here)
                args.Context.AddString($"level {BoonHud.State.Level}, pending {BoonHud.State.Pending}");
            });
            new Terminal.ConsoleCommand("pilgrim_boon_respec", "clear boons, reset to level 1", args =>
            {
                var p = Player.m_localPlayer;
                if (p == null || BoonHud.State == null) { args.Context.AddString("no player / boon state"); return; }
                BoonHud.ForceClose(); BoonHud.State.Respec(); BoonHud.State.Save(p); BoonStats.Apply(p, BoonHud.State);
                args.Context.AddString("boons reset to level 1");
            });
            new Terminal.ConsoleCommand("pilgrim_boon_keystone", "grant a keystone by name (e.g. Euthanasia); no arg lists them", args =>
            {
                var p = Player.m_localPlayer;
                if (p == null || BoonHud.State == null) { args.Context.AddString("no player / boon state"); return; }
                if (args.Length < 2)
                {
                    args.Context.AddString("keystones: " + string.Join(", ",
                        System.Enum.GetNames(typeof(KeystoneId)).Where(n => n != "None")));
                    return;
                }
                if (!System.Enum.TryParse<KeystoneId>(args[1], true, out var id) || id == KeystoneId.None)
                { args.Context.AddString($"unknown keystone '{args[1]}'"); return; }
                if (BoonHud.State.HasKeystone(id)) { args.Context.AddString($"{id} already owned"); return; }
                BoonHud.State.Boons.Add(new Boon { Keystone = id, Rarity = 3 });
                BoonHud.State.Save(p); BoonStats.Apply(p, BoonHud.State);   // Apply publishes ownership to ZDO
                args.Context.AddString($"granted keystone {id}");
            });
            new Terminal.ConsoleCommand("pilgrim_vfx_list", "list vfx prefab names [keyword]", args =>
            {
                string kw = args.Length > 1 ? args[1] : "";
                var names = BoonFx.ListVfx(kw);
                args.Context.AddString($"{names.Count} vfx/fx match '{kw}' — also in log");
                Log.LogInfo($"[Pilgrim] VFX LIST ({names.Count}) kw='{kw}': {string.Join(", ", names)}");
            });
            new Terminal.ConsoleCommand("pilgrim_vfx_tune", "spawn vfx w/ params: <name> [scale] [density] [lifetime] [r g b]", args =>
            {
                if (args.Length < 2) { args.Context.AddString("usage: pilgrim_vfx_tune <name> [scale] [density] [lifetime] [r g b]"); return; }
                float F(int i, float def) => (args.Length > i && float.TryParse(args[i], out var v)) ? v : def;
                float scale = F(2, 1f), density = F(3, 1.5f), life = F(4, 1f);
                Color? tint = args.Length >= 8 ? new Color(F(5, 1f), F(6, 1f), F(7, 1f)) : (Color?)null;
                args.Context.AddString(BoonFx.PreviewTuned(args[1], scale, density, life, tint));
            });




            // ── pilgrim_envstate ────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_envstate", "world env, TOD, raid, wind", args =>
            {
                var em = EnvMan.instance;
                if (em == null) { args.Context.AddString("EnvMan not ready."); return; }

                float  tod       = GetTod();
                string todLabel  = GetTodLabel(tod);
                string curEnv    = GetEnvSetupName(em, "m_currentEnv") ?? "unknown";
                string nextEnv   = GetEnvSetupName(em, "m_nextEnv")    ?? "unknown";
                string debugEnv  = em.m_debugEnv ?? "";
                string schedInfo = Scheduler != null && Scheduler.Active
                    ? $"ON (prob {Scheduler.Probability:P0})"
                    : "OFF";

                double rawSec = ZNet.instance != null ? ZNet.instance.GetTimeSeconds() : 0;
                args.Context.AddString("=== World State ===");
                args.Context.AddString($"TOD         : {tod:F2}  ({todLabel})  [ZNet raw: {rawSec:F0}s  mod1800={rawSec % 1800:F0}]");
                args.Context.AddString($"Current env : {curEnv}{(debugEnv.Length > 0 ? $"  [forced: {debugEnv}]" : "")}");
                args.Context.AddString($"Next env    : {nextEnv}");
                args.Context.AddString($"Is wet      : {EnvMan.IsWet()}");
                args.Context.AddString($"Is cold     : {EnvMan.IsCold()}");
                args.Context.AddString($"Is freezing : {EnvMan.IsFreezing()}");
                args.Context.AddString($"Wind        : {em.GetWindIntensity():F2}  dir {em.GetWindDir()}");
                args.Context.AddString($"Scheduler   : {schedInfo}");

                var res = RandEventSystem.instance;
                if (res != null)
                {
                    object? ev = AnyField(res, "m_activeEvent", "m_currentEvent");
                    bool have  = ev != null && (AnyField(res, "m_haveActiveEvent") is bool b ? b : true);
                    if (have && ev != null)
                    {
                        string evName  = AnyField(ev, "m_name") as string ?? "?";
                        float  evTimer = AnyField(res, "m_eventTimer", "m_timer") is float f ? f : 0f;
                        object? posObj = AnyField(res, "m_eventPos", "m_pos");
                        string  posStr = posObj is Vector3 v ? $"({v.x:F0},{v.z:F0})" : "?";
                        args.Context.AddString($"Active raid : {evName}  |  {evTimer:F0}s  |  @ {posStr}");
                    }
                    else args.Context.AddString("Active raid : none");
                }
            });

            // ── pilgrim_playerstats ─────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_playerstats", "all players stats + party spread", args =>
            {
                var players = Player.GetAllPlayers();
                if (players == null || players.Count == 0) { args.Context.AddString("No players found."); return; }

                args.Context.AddString($"=== Players ({players.Count}) ===");
                var positions = new List<Vector3>();
                foreach (var p in players)
                {
                    string pname = p.GetPlayerName();
                    float hp = p.GetHealth(), maxHp = p.GetMaxHealth();
                    float st = p.GetStamina(), maxSt = p.GetMaxStamina();
                    float ei = p.GetEitr(), maxEi = p.GetMaxEitr();
                    var pos = p.transform.position;
                    positions.Add(pos);

                    string biome  = p.GetCurrentBiome().ToString();
                    var    seman  = p.GetSEMan();
                    var    fxList = seman?.GetStatusEffects();
                    string fx = fxList != null && fxList.Count > 0
                        ? string.Join(", ", fxList.Select(e => string.IsNullOrEmpty(e.m_name) ? e.name : e.m_name))
                        : "none";

                    args.Context.AddString($"--- {pname} ---");
                    args.Context.AddString($"  HP {hp:F0}/{maxHp:F0}  |  Stamina {st:F0}/{maxSt:F0}  |  Eitr {ei:F0}/{maxEi:F0}");
                    args.Context.AddString($"  Biome: {biome}  |  Pos: ({pos.x:F0},{pos.z:F0})");
                    args.Context.AddString($"  Effects: {fx}");
                }

                if (positions.Count > 1)
                {
                    float maxDist = 0f;
                    for (int i = 0; i < positions.Count; i++)
                        for (int j = i + 1; j < positions.Count; j++)
                        {
                            float d = Vector3.Distance(positions[i], positions[j]);
                            if (d > maxDist) maxDist = d;
                        }
                    args.Context.AddString($"Party spread: {maxDist:F0}m");
                }
            });

            // ── pilgrim_clearenv ────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_clearenv", "cancel all Pilgrim weather overrides", args =>
            {
                ClearSkiesExpiry = 0f;
                RainExpiry       = 0f;
                GiantRainExpiry  = 0f;
                WaterWalkExpiry  = 0f;
                SeekEnvExpiry    = 0f;
                DungeonEnvExpiry = 0f;
                HomeEnvExpiry    = 0f;
                if (GiantExpiry > 0f) { var gp = Player.m_localPlayer; if (gp != null) DeactivateGiant(gp); else GiantExpiry = 0f; }
                if (EnvMan.instance != null) EnvMan.instance.m_debugEnv = "";
                EnvMan.instance?.ResetDebugWind();
                args.Context.AddString("Weather overrides cleared.");
            });

            // ── pilgrim_schedule ────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_schedule",
                "pilgrim_schedule [on|off|prob <0-1>|night <e1,e2>|noon <e1,e2>]", args =>
            {
                var s = Scheduler;
                if (s == null) { args.Context.AddString("Scheduler not ready."); return; }
                if (args.Length < 2) { PrintSchedule(args, s); return; }
                switch (args[1].ToLower())
                {
                    case "on":  s.Active = true;  args.Context.AddString("Scheduler ON");  break;
                    case "off": s.Active = false; args.Context.AddString("Scheduler OFF"); break;
                    case "prob":
                        if (args.Length >= 3 && float.TryParse(args[2], out float p))
                        { s.Probability = Mathf.Clamp01(p); args.Context.AddString($"Probability → {s.Probability:P0}"); }
                        break;
                    case "night":
                        if (args.Length >= 3)
                        { s.NightPool = args[2].Split(',').Select(x => x.Trim()).ToList(); args.Context.AddString($"Night pool → {string.Join(", ", s.NightPool)}"); }
                        break;
                    case "noon":
                        if (args.Length >= 3)
                        { s.NoonPool = args[2].Split(',').Select(x => x.Trim()).ToList(); args.Context.AddString($"Noon pool → {string.Join(", ", s.NoonPool)}"); }
                        break;
                    default: PrintSchedule(args, s); break;
                }
            });

            // ── pilgrim_bird ─────────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_bird",
                "pilgrim_bird [n|s|e|w] — send a crow flying in a direction (default: north)", args =>
            {
                if (Scheduler == null) { args.Context.AddString("Scheduler not ready."); return; }
                string dir = args.Length > 1 ? args[1].ToLower() : "n";
                Vector3 direction = dir switch {
                    "s" => new Vector3(0, 0, -1),
                    "e" => new Vector3(1, 0, 0),
                    "w" => new Vector3(-1, 0, 0),
                    _   => new Vector3(0, 0, 1),  // north = +Z
                };
                BroadcastBird(direction);
                args.Context.AddString($"Bird away ({dir}).");
            });

            // ── pilgrim_traders ─────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_traders",
                "show trader met status and distances", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) { args.Context.AddString("No player."); return; }
                args.Context.AddString("=== Trader State ===");
                foreach (var loc in Plugin.TraderLocations)
                {
                    bool met = Plugin.HasMetTrader(loc);
                    bool found = Plugin.FindClosestLocation(loc, player.transform.position, out Vector3 pos);
                    string dist = found ? $"{Vector3.Distance(player.transform.position, pos):F0}m" : "not found";
                    args.Context.AddString($"  {loc}: met={met}  dist={dist}  pos={pos}");
                }
            });

            // ── pilgrim_learn / pilgrim_forget ──────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_learn",
                "pilgrim_learn [ritual|all] — unlock ritual discovery (for testing)", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                string target = args.Args.Length > 1 ? args.Args[1].ToLower() : "all";
                foreach (var (_, _, key, display) in Plugin.RitualItemMap)
                {
                    if (target != "all" && key != target) continue;
                    LearnRitual(player, key, display);
                }
                args.Context.AddString(target == "all" ? "All rituals learned." : $"Learned: {target}");
            });

            new Terminal.ConsoleCommand("pilgrim_ritual_kit",
                "pilgrim_ritual_kit — spawn one of each ritual ingredient into your inventory", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                int spawned = 0, skipped = 0;
                var seen = new HashSet<string>();
                foreach (var (match, prefix, key, _) in Plugin.RitualItemMap)
                {
                    string prefabName = prefix
                        ? (Plugin.Cfg.Rituals.Items.TryGetValue(key, out var rc) ? rc.Item.TrimEnd('*') : match)
                        : match;
                    if (!seen.Add(prefabName)) continue;
                    var added = player.GetInventory().AddItem(prefabName, 1, 1, 0, 0L, "", false);
                    if (added != null) spawned++;
                    else skipped++;
                }
                args.Context.AddString($"Ritual kit: {spawned} items added, {skipped} prefabs not found.");
            });

            new Terminal.ConsoleCommand("pilgrim_forget",
                "pilgrim_forget [ritual|all] — reset ritual discovery", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                string target = args.Args.Length > 1 ? args.Args[1].ToLower() : "all";
                foreach (var (_, _, key, _) in Plugin.RitualItemMap)
                {
                    if (target != "all" && key != target) continue;
                    player.m_customData.Remove($"ath_known_{key}");
                }
                args.Context.AddString(target == "all" ? "All rituals forgotten." : $"Forgotten: {target}");
            });

            // ── pilgrim_shuffle_ritual_map ──────────────────────────────────────────────
            // Reroll which effect each offering triggers, and scatter every player's memory.
            // Server-authoritative: the generation is persisted in ZoneSystem global keys (saved
            // with the world + replicated), then a routed RPC tells every client to forget and
            // re-derive σ. Players offline during the shuffle forget on their next spawn.
            new Terminal.ConsoleCommand("pilgrim_shuffle_ritual_map",
                "pilgrim_shuffle_ritual_map — reroll the ritual item↔effect mapping; all players forget and must relearn", args =>
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer())
                { args.Context.AddString("Run this on the host / dedicated server — the mapping is world-authoritative."); return; }
                if (!Plugin.Cfg.Rituals.RandomizeMapping)
                    args.Context.AddString("Note: rituals.randomize_mapping is OFF — the shuffle persists but has no effect until it's enabled.");

                Plugin.RitualGeneration = Plugin.ReadRitualGeneration() + 1;
                Plugin.WriteRitualGeneration(Plugin.RitualGeneration);
                // Broadcast to Everybody (incl. this host) so each client forgets + re-derives σ.
                ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_RitualForget", Plugin.RitualGeneration);

                args.Context.AddString($"Ritual map reshuffled (generation {Plugin.RitualGeneration}). All players forget and must relearn.");
                args.Context.AddString("Use pilgrim_show_ritual_map to see the new offering→effect table.");
            });

            // ── pilgrim_reset_ritual_map ────────────────────────────────────────────────
            // Restore the default (config / un-randomized) mapping for the whole world. Stores the
            // identity sentinel (generation -1) so σ is identity even while randomize_mapping is on;
            // persisted + replicated + forget exactly like a reshuffle. pilgrim_shuffle_ritual_map
            // re-randomizes from here.
            new Terminal.ConsoleCommand("pilgrim_reset_ritual_map",
                "pilgrim_reset_ritual_map — restore the default (un-randomized) ritual mapping for all players", args =>
            {
                if (ZNet.instance == null || !ZNet.instance.IsServer())
                { args.Context.AddString("Run this on the host / dedicated server — the mapping is world-authoritative."); return; }

                Plugin.RitualGeneration = Plugin.RitualGenIdentity;
                Plugin.WriteRitualGeneration(Plugin.RitualGeneration);
                ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, "Pilgrim_RitualForget", Plugin.RitualGeneration);

                args.Context.AddString("Ritual map reset to the default (un-randomized) mapping. All players forget and must relearn.");
                args.Context.AddString("Use pilgrim_shuffle_ritual_map to randomize again.");
            });

            // ── pilgrim_show_ritual_map ─────────────────────────────────────────────────
            // Print the current offering→effect mapping under the active permutation σ.
            new Terminal.ConsoleCommand("pilgrim_show_ritual_map",
                "pilgrim_show_ritual_map — print the current ritual item→effect mapping", args =>
            {
                var sigma = Plugin.RitualPermutation();
                string genLabel = !Plugin.Cfg.Rituals.RandomizeMapping ? "feature off — default mapping"
                                : Plugin.RitualGeneration < 0 ? "reset — default mapping"
                                : $"generation {Plugin.RitualGeneration}";
                args.Context.AddString($"=== Ritual Map ({genLabel}) ===");
                var items = Plugin.Cfg.Rituals.Items;
                foreach (var (_, _, key, display) in Plugin.RitualItemMap)
                {
                    string effectKey = sigma.TryGetValue(key, out var ek) ? ek : key;
                    string effectDesc = items.TryGetValue(effectKey, out var rc) && !string.IsNullOrEmpty(rc.HoverText)
                        ? rc.HoverText : effectKey;
                    args.Context.AddString($"  {display,-18} → {effectDesc}");
                }
            });

            // ── pilgrim_ritual_history ─────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_ritual_history",
                "pilgrim_ritual_history — print ritual usage history for this character", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                var lines = new System.Collections.Generic.List<string>();
                foreach (var (_, _, key, _) in Plugin.RitualItemMap)
                {
                    var dataKey = $"ath_uses_{key}";
                    if (!player.m_customData.TryGetValue(dataKey, out var s)) continue;
                    lines.Add($"  {key}: {s}");
                }
                if (lines.Count == 0) { args.Context.AddString("No rituals performed yet."); return; }
                lines.Sort();
                args.Context.AddString("Ritual usage:");
                foreach (var line in lines) args.Context.AddString(line);
            });

            // ── pilgrim_inspect ─────────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_inspect",
                "pilgrim_inspect — identify the nearest structure and report its composition", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;

                // Seed: find nearest player-built piece within 5m (must have Piece component)
                var seed = Physics.OverlapSphere(player.transform.position, 5f)
                    .Select(c => c.GetComponentInParent<WearNTear>())
                    .Where(w => w != null && w.GetComponent<Piece>() != null)
                    .OrderBy(w => Vector3.Distance(w.transform.position, player.transform.position))
                    .FirstOrDefault();

                if (seed == null)
                {
                    args.Context.AddString("[inspect] No structure within 5m.");
                    return;
                }

                var visited = Plugin.FloodFillStructure(seed);

                // Tally pieces
                var counts        = new SortedDictionary<string, int>();
                var materialTotals = new SortedDictionary<string, int>();
                var masterBounds  = new Bounds();
                bool boundsInit   = false;
                int groundCount    = 0;
                float totalHealth  = 0f;
                int roofCount      = 0;
                float minSupport = float.MaxValue;
                float maxSupport = float.MinValue;
                int fullSupport  = 0;
                var supportField    = typeof(WearNTear).GetField("m_support", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                var getMaxSupport  = typeof(WearNTear).GetMethod("GetMaxSupport", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                int terrainMask    = LayerMask.GetMask("terrain");

                foreach (var w in visited)
                {
                    string nameLower = w.gameObject.name.Replace("(Clone)", "").Trim().ToLower();
                    string display   = w.gameObject.name.Replace("(Clone)", "").Trim();
                    counts.TryGetValue(display, out int c);
                    counts[display] = c + 1;

                    // Bounds via non-trigger colliders only (triggers are heat/light radii, not geometry)
                    foreach (var col in w.GetComponentsInChildren<Collider>())
                    {
                        if (col.isTrigger) continue;
                        var b = col.bounds;
                        if (!boundsInit) { masterBounds = b; boundsInit = true; }
                        else masterBounds.Encapsulate(b);
                    }

                    float py = w.transform.position.y;
                    // Raycast downward to terrain only — GetSolidHeight includes structures and lies
                    float pieceGround = py;
                    var rayOrigin = new Vector3(w.transform.position.x, py + 50f, w.transform.position.z);
                    if (Physics.Raycast(rayOrigin, Vector3.down, out var terrainHit, 200f, terrainMask))
                        pieceGround = terrainHit.point.y;
                    if (py <= pieceGround + 1f) groundCount++;
                    if (nameLower.Contains("roof")) roofCount++;

                    // Structural support
                    if (supportField != null)
                    {
                        float sv  = (float)(supportField.GetValue(w) ?? 0f);
                        float max = getMaxSupport != null ? (float)(getMaxSupport.Invoke(w, null) ?? sv) : sv;
                        if (sv < minSupport) minSupport = sv;
                        if (sv > maxSupport) maxSupport = sv;
                        if (max > 0f && sv >= max * 0.99f) fullSupport++;
                    }

                    // Health
                    var zv = w.GetComponent<ZNetView>();
                    if (zv != null) totalHealth += zv.GetZDO()?.GetFloat(ZDOVars.s_health, w.m_health) / w.m_health ?? 1f;
                    else totalHealth += 1f;

                    // Material requirements from Piece.m_resources
                    var piece = w.GetComponent<Piece>();
                    if (piece?.m_resources != null)
                        foreach (var req in piece.m_resources)
                            if (req?.m_resItem?.m_itemData?.m_shared?.m_name is string matName && req.m_amount > 0)
                            {
                                string label = req.m_resItem.gameObject.name.Replace("(Clone)", "").Trim();
                                materialTotals.TryGetValue(label, out int mc);
                                materialTotals[label] = mc + req.m_amount;
                            }
                }

                // Max comfort from piece components
                int maxComfort = 0;
                var stationCounts = new SortedDictionary<string, int>();
                foreach (var w in visited)
                {
                    var piece = w.GetComponent<Piece>();
                    if (piece != null && piece.m_comfort > maxComfort)
                        maxComfort = piece.m_comfort;
                    // Crafting stations and their extensions
                    if (w.GetComponent<CraftingStation>() != null || w.GetComponent<StationExtension>() != null)
                    {
                        string sName = w.gameObject.name.Replace("(Clone)", "").Trim();
                        stationCounts.TryGetValue(sName, out int sc);
                        stationCounts[sName] = sc + 1;
                    }
                }

                int total        = visited.Count;
                float height     = boundsInit ? masterBounds.size.y : 0f;
                float footprintX = boundsInit ? masterBounds.size.x : 0f;
                float footprintZ = boundsInit ? masterBounds.size.z : 0f;
                float diagonal   = Mathf.Sqrt(footprintX * footprintX + footprintZ * footprintZ);
                string shape     = diagonal < 0.1f ? "point" : height / diagonal > 1.5f ? "tower" : height / diagonal > 0.6f ? "balanced" : "hall";
                float avgHealth  = total > 0 ? totalHealth / total * 100f : 0f;

                // Shelter fraction — sample grid across footprint at ground level
                int sheltered = 0, sampleTotal = 0;
                if (boundsInit)
                {
                    float step = 1f;
                    // Sample at 1m above ground level (not bounding box bottom, which may be below terrain)
                    var center = masterBounds.center;
                    float groundAtCenter = ZoneSystem.instance?.GetSolidHeight(new Vector3(center.x, center.y, center.z)) ?? masterBounds.min.y;
                    float sampleY = groundAtCenter + 1f;
                    for (float sx = masterBounds.min.x; sx <= masterBounds.max.x; sx += step)
                    for (float sz = masterBounds.min.z; sz <= masterBounds.max.z; sz += step)
                    {
                        var samplePos = new Vector3(sx, sampleY, sz);
                        Cover.GetCoverForPoint(samplePos, out float coverPct, out bool _);
                        sampleTotal++;
                        if (coverPct > 0f) sheltered++;
                    }
                }
                float shelterPct = sampleTotal > 0 ? (float)sheltered / sampleTotal * 100f : 0f;
                args.Context.AddString($"[inspect dbg] bounds={masterBounds.min:F1} to {masterBounds.max:F1} sampleY={masterBounds.min.y + 0.5f:F1} sheltered={sheltered}/{sampleTotal}");

                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"<color=orange>── Structure ({total} pieces) ──</color>");
                sb.AppendLine($"Height: <color=white>{height:F1}m</color>  Footprint: <color=white>{footprintX:F0}x{footprintZ:F0}m</color>  Shape: <color=white>{shape}</color>");
                sb.AppendLine($"Ground: <color=white>{groundCount}</color>  Roof: <color=white>{roofCount}</color>  Shelter: <color=white>{shelterPct:F0}%</color>  Health: <color=white>{avgHealth:F0}%</color>");
                if (supportField != null)
                    sb.AppendLine($"Support: full={fullSupport}/{total}  min={minSupport:F0}  max={maxSupport:F0}");
                sb.AppendLine($"Comfort: <color=white>{maxComfort}</color>");
                string matStr = string.Join("  ", materialTotals.Select(kv => $"<color=yellow>{kv.Key}</color>×{kv.Value}"));
                sb.AppendLine($"Materials: {matStr}");
                if (stationCounts.Count > 0)
                {
                    string stStr = string.Join("  ", stationCounts.Select(kv => $"<color=cyan>{kv.Key}</color>×{kv.Value}"));
                    sb.AppendLine($"Stations: {stStr}");
                }
                sb.AppendLine("<color=grey>────────────────</color>");
                foreach (var kv in counts)
                    sb.AppendLine($"  <color=yellow>{kv.Key}</color>: {kv.Value}");

                string report = sb.ToString().TrimEnd();
                args.Context.AddString(report);
                MessageHudTimerPatch.ExtendNextCenter = true;
                player.Message(MessageHud.MessageType.Center, report);

                // Flash all pieces green so the player can see the extent of the structure
                ((MonoBehaviour)plugin).StartCoroutine(FlashPieces(visited.Select(w => w.gameObject).ToList()));
            });







            // ── pilgrim_upgrade_cart ─────────────────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_upgrade_cart",
                "upgrade nearest cart capacity (or Shift+E on cart)", args =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                var cart = CartUpgrade.FindNearest(player, 10f);
                if (cart == null) { args.Context.AddString("No cart within 10m."); return; }
                CartUpgrade.Upgrade(player, cart, args);
            });

            // ── pilgrim_envlist ───────────────────────────────────
            new Terminal.ConsoleCommand("pilgrim_envlist", "lists all registered environments", args =>
            {
                var em = EnvMan.instance;
                if (em == null) { args.Context.AddString("EnvMan not ready."); return; }
                args.Context.AddString($"=== Environments ({em.m_environments.Count}) ===");
                foreach (var e in em.m_environments) args.Context.AddString($"  {e.m_name}");
            });



        }

        // ── Env helper: set debugEnv only if the name is registered, fall back to vanilla ──
        internal static void SetDebugEnvSafe(string name, string vanillaFallback = "")
        {
            if (EnvMan.instance == null) return;
            bool exists = EnvMan.instance.m_environments?.Exists(e => e.m_name == name) ?? false;
            EnvMan.instance.m_debugEnv = exists ? name : vanillaFallback;
        }

        // ── Seek logic (shared by command + food trigger) ───────────────────

        // Pending seek state — held while waiting for server RPC response
        static string?  _seekPendingBossName;
        static string?  _seekPendingMessage;
        static float    _seekPendingMult;
        static Terminal? _seekPendingCtx;
        static string?  _seekPendingIngredient;

        internal static void ActivateSeek(Terminal? ctx = null, string message = "The wind stirs.", float mult = 1f, string? ingredient = null)
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            SeekOverrideTarget = null;
            BossSeekTarget = null;
            var (bossName, prefabName) = GetNextBoss(player);
            if (bossName == null)
            {
                Msg(ctx, "All known bosses defeated. The path is your own.");
                return;
            }

            _seekPendingBossName   = bossName;
            _seekPendingMessage    = message;
            _seekPendingMult       = mult;
            _seekPendingCtx        = ctx;
            _seekPendingIngredient = ingredient;

            if (ZNet.instance != null && ZNet.instance.IsServer())
            {
                Vector3 altarPos = Vector3.zero;
                if (ZoneSystem.instance != null &&
                    ZoneSystem.instance.FindClosestLocation(prefabName!, player.transform.position, out var loc))
                    altarPos = loc.m_position;
                CompleteSeek(altarPos);
            }
            else
            {
                ZRoutedRpc.instance.InvokeRoutedRPC("Pilgrim_SeekAltarRequest",
                    prefabName!, player.transform.position);
            }
        }

        internal static void CompleteSeek(Vector3 altarPos)
        {
            var player = Player.m_localPlayer;
            if (player == null) return;

            string bossName    = _seekPendingBossName   ?? "???";
            string message     = _seekPendingMessage    ?? "The wind stirs.";
            float  mult        = _seekPendingMult;
            var    ctx         = _seekPendingCtx;
            string? ingredient = _seekPendingIngredient;
            _seekPendingBossName   = null;
            _seekPendingCtx        = null;
            _seekPendingIngredient = null;

            bool altarFound = altarPos != Vector3.zero;

            if (!altarFound)
            {
                if (ingredient != null)
                {
                    player.GetInventory().AddItem(ingredient, 1, 1, 0, 0, "", false);
                    RitualCooldownRemaining = 0f;
                }
                player.Message(MessageHud.MessageType.Center, $"Seeking {bossName} — altar not yet revealed.");
                return;
            }

            BroadcastSeekTarget("boss", altarPos, SeekEnvDuration * mult, "LastLight", "Twilight_Clear");

            Vector3 playerPos = player.transform.position;
            float dx    = altarPos.x - playerPos.x;
            float dz    = altarPos.z - playerPos.z;
            float dist  = Mathf.Sqrt(dx * dx + dz * dz);
            float angle = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
            if (angle < 0) angle += 360f;

            if (ctx != null)
            {
                Msg(ctx, $"=== Guiding Wind ===");
                Msg(ctx, $"Seek     : {bossName}");
                Msg(ctx, $"Distance : {dist:F0}m  ({dist / 1000f:F1}km)");
                Msg(ctx, $"Bearing  : {angle:F0}°");
                Msg(ctx, $"Follow the wind.");
            }
            else
            {
                player.Message(MessageHud.MessageType.Center, message.Replace("{boss}", bossName));
            }
        }

        // ── Ping logic ──────────────────────────────────────────────────────

        internal static void ActivateCooldownReset(Player player, string message = "The flame accepts your offering. {power} is ready.", float mult = 1f)
        {
            var rf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var powerField    = typeof(Player).GetField("m_guardianPower",         rf);
            var cooldownField = typeof(Player).GetField("m_guardianPowerCooldown", rf);

            string? powerName = powerField?.GetValue(player) as string;
            if (string.IsNullOrEmpty(powerName))
            {
                player.Message(MessageHud.MessageType.Center, "No forsaken power to reset.");
                return;
            }
            float currentCooldown = cooldownField?.GetValue(player) is float cd ? cd : 0f;
            if (currentCooldown <= 0f)
            {
                player.Message(MessageHud.MessageType.Center, "Your power is already ready.");
                return;
            }
            cooldownField?.SetValue(player, 0f);
            var se = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == powerName);
            string displayName = se?.m_name ?? powerName;
            player.Message(MessageHud.MessageType.Center, message.Replace("{power}", displayName));

            RainExpiry = Time.time + RainDuration * mult;
            BroadcastEnv("Rain", "Rain");
        }

        // ── Dungeon seeker ritual ───────────────────────────────────────────

        static readonly string[] DungeonLocations = {
            "Crypt2", "Crypt3", "Crypt4",                       // burial chambers (Black Forest)
            "TrollCave02",                                      // troll caves (Black Forest)
            "SunkenCrypt4",                                     // sunken crypts (Swamp)
            "MountainCave02",                                   // mountain caves (Mountain)
            "GoblinCamp2",                                          // fuling camp (Plains)
            "Hildir_crypt", "Hildir_cave", "Hildir_plainsfortress", // Hildir dungeons
            "Mistlands_DvergrTownEntrance1", "Mistlands_DvergrTownEntrance2", // infested mines (Mistlands)
            "CharredFortress",                                  // Ashlands ruins
            "MorgenHole1", "MorgenHole2", "MorgenHole3",       // morgen dens (Ashlands)
        };

        static readonly string[] TraderLocations = {
            "Vendor_BlackForest", // Haldor
            "Hildir_camp",        // Hildir
            "BogWitch_Camp",      // Bog Witch
        };

        const string TraderMetPrefix = "pilgrim_met_";

        internal static bool HasMetTrader(string locationName)
        {
            var key = TraderMetPrefix + locationName;
            return Player.m_localPlayer?.m_customData.ContainsKey(key) == true;
        }

        internal static void MarkTraderMet(Vector3 traderPos)
        {
            var player = Player.m_localPlayer;
            if (player == null) return;
            // Find which of our known trader zones is closest to this NPC position
            string bestLoc = "";
            float bestDist = float.MaxValue;
            foreach (var loc in TraderLocations)
            {
                if (!FindClosestLocation(loc, traderPos, out Vector3 zonePos)) continue;
                float d = Vector3.Distance(traderPos, zonePos);
                if (d < bestDist) { bestDist = d; bestLoc = loc; }
            }
            if (bestLoc != "" && bestDist < 500f)
            {
                player.m_customData[TraderMetPrefix + bestLoc] = "1";
                Log.LogInfo($"[Trader] Marked met: {bestLoc} (dist={bestDist:F0}m)");
            }
            else Log.LogWarning($"[Trader] MarkTraderMet called but no match: pos={traderPos} bestLoc='{bestLoc}' bestDist={bestDist:F0}m");
        }

        static System.Reflection.MethodInfo? _isExploredMethod;
        static bool IsUnexplored(Vector3 pos)
        {
            if (Minimap.instance == null) return true;

            _isExploredMethod ??= typeof(Minimap).GetMethod("IsExplored",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (_isExploredMethod == null) return true;
            var result = _isExploredMethod.Invoke(Minimap.instance, new object[] { pos });
            return result is bool b && !b;
        }

        static bool FindNearestUnexplored(string[] locationNames, Vector3 from, out Vector3 bestPos, out string bestName, out float bestDist)
        {
            bestPos = Vector3.zero; bestName = ""; bestDist = float.MaxValue;
            foreach (var loc in locationNames)
            {
                if (!FindClosestLocation(loc, from, out Vector3 pos)) continue;
                if (!IsUnexplored(pos)) continue;
                float d = Vector3.Distance(from, pos);
                if (d < bestDist) { bestDist = d; bestPos = pos; bestName = loc; }
            }
            return bestDist < float.MaxValue;
        }

        // Gather ALL instances of the requested location prefabs from ZoneSystem
        internal static Dictionary<string, List<Vector3>> GatherAllLocations(string[] prefabNames)
        {
            var results = new Dictionary<string, List<Vector3>>();
            foreach (var n in prefabNames) results[n] = new List<Vector3>();
            var zs = ZoneSystem.instance;
            if (zs == null) return results;
            var nameSet = new HashSet<string>(prefabNames);
            foreach (var kvp in zs.m_locationInstances)
            {
                string prefab = kvp.Value.m_location.m_prefabName;
                if (nameSet.Contains(prefab))
                    results[prefab].Add(kvp.Value.m_position);
            }
            return results;
        }

        // Ask the server for all positions of a set of location prefabs, then invoke callback on client
        internal static void RequestLocations(string[] prefabNames, Vector3 refPos, System.Action<Dictionary<string, List<Vector3>>> callback)
        {
            if (ZNet.instance != null && ZNet.instance.IsServer())
            {
                callback(GatherAllLocations(prefabNames));
                return;
            }
            _pendingLocationsCallback = callback;
            var pkg = new ZPackage();
            pkg.Write(prefabNames.Length);
            foreach (var n in prefabNames) pkg.Write(n);
            ZRoutedRpc.instance.InvokeRoutedRPC("Pilgrim_SeekLocationsRequest", pkg);
        }

        internal static System.Action<Dictionary<string, List<Vector3>>>? _pendingLocationsCallback;

        // Set the local seek target and env expiry for the given seek type
        internal static void ApplySeekTargetLocal(string seekType, Vector3 target, float duration)
        {
            bool hasTarget = target != Vector3.zero;
            if (seekType == "boss")
            {
                BossSeekTarget   = hasTarget ? target : (Vector3?)null;
                SeekEnvExpiry    = Time.time + duration;
            }
            else
            {
                SeekOverrideTarget = hasTarget ? target : (Vector3?)null;
                DungeonEnvExpiry   = Time.time + duration;
            }
            var seTemplate = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_GuidingWind") ?? GuidingWindSE;
            if (seTemplate != null)
            {
                seTemplate.m_ttl = duration;
                Player.m_localPlayer?.GetSEMan().AddStatusEffect(seTemplate, true);
            }
        }

        // Broadcast a seek target to all peers so everyone gets guiding wind toward the same goal
        internal static void BroadcastSeekTarget(string seekType, Vector3 target, float duration, string envName, string envFallback)
        {
            ApplySeekTargetLocal(seekType, target, duration);
            SetDebugEnvSafe(envName, envFallback);
            if (ZNet.instance == null) return;
            foreach (var peer in ZNet.instance.GetPeers())
            {
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, "Pilgrim_SetEnv", envName, envFallback);
                var pkg = new ZPackage();
                pkg.Write(seekType);
                pkg.Write(target.x); pkg.Write(target.y); pkg.Write(target.z);
                pkg.Write(duration);
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, "Pilgrim_SetSeekTarget", pkg);
            }
        }

        static List<Minimap.PinData>? GetAllPins()
        {
            if (Minimap.instance == null) return null;
            var f = typeof(Minimap).GetField("m_pins",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return f?.GetValue(Minimap.instance) as List<Minimap.PinData>;
        }

        static bool HasPinNamed(string name)
        {
            var pins = GetAllPins();
            if (pins == null) return false;
            foreach (var pin in pins)
                if (pin.m_save && string.Equals(pin.m_name, name, System.StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        internal static void ActivateDungeonSeek(Player player, string trophyPrefab, string message = "The veil parts — something stirs nearby.")
        {
            var from = player.transform.position;
            RequestLocations(DungeonLocations, from, results =>
            {
                // Find nearest unexplored across all returned positions
                Vector3 bestPos = Vector3.zero; string bestName = ""; float bestDist = float.MaxValue;
                foreach (var kv in results)
                    foreach (var pos in kv.Value)
                    {
                        if (!IsUnexplored(pos)) continue;
                        float d = Vector3.Distance(from, pos);
                        if (d < bestDist) { bestDist = d; bestPos = pos; bestName = kv.Key; }
                    }

                var p = Player.m_localPlayer;
                if (p == null) return;
                if (bestDist == float.MaxValue)
                {
                    p.Message(MessageHud.MessageType.Center, "The spirits do not answer. No unexplored dungeon found.");
                    return;
                }

                BroadcastSeekTarget("dungeon", bestPos, DungeonEnvDuration, "VoidWhisper", "ThunderStorm");
                p.Message(MessageHud.MessageType.Center, message);
                Log.LogInfo($"[EnvR] Dungeon seek: {bestName} at {bestDist:F0}m");
            });
        }

        internal static void ActivateTraderSeek(Player player)
        {
            var from = player.transform.position;
            RequestLocations(TraderLocations, from, results =>
            {
                float bestUnknownDist = float.MaxValue, bestKnownDist = float.MaxValue;
                Vector3 bestUnknownPos = Vector3.zero, bestKnownPos = Vector3.zero;
                string bestUnknownName = "", bestKnownName = "";

                foreach (var kv in results)
                    foreach (var pos in kv.Value)
                    {
                        float d = Vector3.Distance(from, pos);
                        if (!HasMetTrader(kv.Key)) { if (d < bestUnknownDist) { bestUnknownDist = d; bestUnknownPos = pos; bestUnknownName = kv.Key; } }
                        else                        { if (d < bestKnownDist)   { bestKnownDist = d;   bestKnownPos = pos;   bestKnownName = kv.Key; } }
                    }

                Vector3 bestPos  = bestUnknownName != "" ? bestUnknownPos  : bestKnownPos;
                string  bestName = bestUnknownName != "" ? bestUnknownName : bestKnownName;
                float   bestDist = bestUnknownName != "" ? bestUnknownDist : bestKnownDist;

                var p = Player.m_localPlayer;
                if (p == null) return;
                if (bestDist == float.MaxValue)
                {
                    p.Message(MessageHud.MessageType.Center, "The merchants are beyond reach.");
                    return;
                }

                p.Message(MessageHud.MessageType.Center, Cfg.Rituals.Items.GetValueOrDefault("seek_trader")?.Message ?? "Gold calls to gold...");
                Log.LogInfo($"[EnvR] Trader seek: {bestName} at {bestDist:F0}m");

                var dir = bestPos - from; dir.y = 0f;
                if (dir != Vector3.zero && Scheduler != null)
                    BroadcastBird(dir.normalized);
            });
        }

        // ── Kindle ritual ───────────────────────────────────────────────────

        internal static void ActivateKindle(Player player, string message = "The darkness yields.")
        {
            const float radius = 300f;
            int count = 0;
            foreach (var fp in Object.FindObjectsOfType<Fireplace>())
            {
                if (Vector3.Distance(fp.transform.position, player.transform.position) > radius) continue;
                var nview = fp.GetComponent<ZNetView>();
                if (nview == null || !nview.IsValid()) continue;
                nview.InvokeRPC(ZNetView.Everybody, "RPC_SetFuelAmount", fp.m_maxFuel);
                count++;
            }
            string msg = count > 0 ? message : "No fires nearby to kindle.";
            player.Message(MessageHud.MessageType.Center, msg);
            Log.LogInfo($"[Pilgrim] Kindle: lit {count} fires within {radius}m");
        }

        // ── Player seeker ritual ────────────────────────────────────────────

        internal static void ActivatePlayerSeek(Player player)
        {
            Player? nearest = null;
            float bestDist = float.MaxValue;
            foreach (var p in Player.GetAllPlayers())
            {
                if (p == player) continue;
                float d = Vector3.Distance(player.transform.position, p.transform.position);
                if (d < bestDist) { bestDist = d; nearest = p; }
            }

            if (nearest == null)
            {
                player.Message(MessageHud.MessageType.Center, "You are alone...");
                return;
            }

            var dir = nearest.transform.position - player.transform.position;
            dir.y = 0f;
            if (dir != Vector3.zero && Scheduler != null)
                BroadcastBird(dir.normalized);

            player.Message(MessageHud.MessageType.Center, "Find fellowship.");
            Log.LogInfo($"[EnvR] Player seek: {nearest.GetPlayerName()} at {bestDist:F0}m");
        }

        // ── Home seeker ritual ──────────────────────────────────────────────

        // Wake up at home: the Thistle ritual makes you Homesick (no timer; cleared on death or waking).
        // While Homesick, any bed sleeps without claiming it or moving your spawn (the Shift+E path), and
        // waking from a real sleep teleports you to your spawn bed via Player.TeleportTo, so no
        // portal-style ore/teleportable-item restriction applies.
        internal static SE_Homesick HomesickSE;
        internal static bool IsHomesick(Player p) =>
            p != null && HomesickSE != null && p.GetSEMan().HaveStatusEffect(HomesickSE.NameHash());

        internal const string HomesickKey = "ath_homesick";   // m_customData flag: Homesick survives relog

        internal static void ClearHomesick(Player player)
        {
            player.m_customData.Remove(HomesickKey);
            if (HomesickSE != null) player.GetSEMan().RemoveStatusEffect(HomesickSE.NameHash(), quiet: true);
        }

        internal static void ActivateHomesick(Player player, string message)
        {
            ApplyHomesickSE(player);
            player.m_customData[HomesickKey] = "1";
            if (message != null) player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo("[Pilgrim] WakeHome: homesick armed");
        }

        internal static void ApplyHomesickSE(Player player)
        {
            if (HomesickSE == null)
            {
                HomesickSE = ScriptableObject.CreateInstance<SE_Homesick>();
                HomesickSE.name      = "SE_Homesick";
                HomesickSE.m_name    = "Homesick";
                HomesickSE.m_tooltip = "Sleep in any bed, and wake in your own.";
                HomesickSE.m_ttl     = 0f;
            }
            player.GetSEMan().AddStatusEffect(HomesickSE, resetTime: true);
        }

        internal static void WakeHome(Player player)
        {
            ClearHomesick(player);
            var profile = Game.instance?.GetPlayerProfile();
            if (profile == null || !profile.HaveCustomSpawnPoint())
            { player.Message(MessageHud.MessageType.Center, "You wake, but have no home to return to."); return; }
            var bedPos = profile.GetCustomSpawnPoint();
            Log.LogInfo($"[Pilgrim] WakeHome: {player.transform.position} -> {bedPos}");
            player.AttachStop();
            player.TeleportTo(bedPos + Vector3.up * 0.5f, player.transform.rotation, true);
        }

        internal static void ActivateHomeSeek(Player player, string message = "The flower carries you home...")
        {
            // Find a bed owned by this player in loaded zones
            Bed? myBed = null;
            float closestBed = float.MaxValue;
            foreach (var bed in Object.FindObjectsOfType<Bed>())
            {
                var isMine = typeof(Bed).GetMethod("IsMine", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (isMine?.Invoke(bed, null) is not true) continue;
                float d = Vector3.Distance(player.transform.position, bed.transform.position);
                if (d < closestBed) { closestBed = d; myBed = bed; }
            }

            Vector3 spawnPos = myBed != null ? myBed.transform.position : Vector3.zero;
            Log.LogInfo($"[EnvR] HomeSeek: bed={myBed?.name} pos={spawnPos} dist={closestBed:F0}m");

            if (spawnPos == Vector3.zero)
            {
                player.Message(MessageHud.MessageType.Center, "No bed found in loaded area — travel closer to home.");
                return;
            }

            SeekOverrideTarget = spawnPos;
            HomeEnvExpiry = Time.time + HomeEnvDuration;
            BroadcastEnv("DreamWalk", "Meadows_Clouds");

            var seTemplate = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_GuidingWind")
                             ?? GuidingWindSE;
            if (seTemplate != null)
                player.GetSEMan().AddStatusEffect(seTemplate, true);

            float dist = Vector3.Distance(player.transform.position, spawnPos);
            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[EnvR] Home seek: bed at {spawnPos}, dist {dist:F0}m");
        }

        // ── Feather ritual — no fall damage for 60s ─────────────────────────

        internal static void ActivateFeatherRitual(Player player, string message = "Light as a feather — fall without fear.", float mult = 1f, bool jumpBoost = false)
        {
            // Grab the equip SE from the Feather Cape item prefab
            var capePrefab = ZNetScene.instance?.GetPrefab("CapeFeather");
            var itemDrop = capePrefab?.GetComponent<ItemDrop>();
            var featherSE = itemDrop?.m_itemData?.m_shared?.m_equipStatusEffect;

            if (featherSE == null)
            {
                player.Message(MessageHud.MessageType.Center, "The feathers scatter in the wind... (feather SE not found)");
                Log.LogWarning("[EnvR] CapeFeather SE not found — check prefab name");
                return;
            }

            // Clone it with a custom TTL so it expires after 60s
            var se = Object.Instantiate(featherSE);
            se.name           = "SE_PilgrimFeather"; // fixed name so RelinquishAll can remove by hash
            float featherDur  = 60f * mult;
            se.m_ttl          = featherDur;
            se.m_startMessage = "";
            se.m_stopMessage  = "";

            player.GetSEMan().AddStatusEffect(se, true);
            FeatherRitualExpiry = Time.time + featherDur;
            if (jumpBoost && !FeatherJumpActive)
            {
                player.m_jumpForce *= FeatherJumpMult;
                FeatherJumpActive = true;
            }
            player.Message(MessageHud.MessageType.Center, message);
        }

        // ── Clear skies ritual ──────────────────────────────────────────────

        internal static void ActivateClearSkies(Player player, string message = "The clouds part.", float mult = 1f)
        {
            ClearSkiesExpiry = Time.time + ClearSkiesDuration * mult;
            BroadcastEnv("Clear", "Clear");
            float windAngle = player.transform.eulerAngles.y;
            BroadcastWind(windAngle, 0.8f);
            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Clear skies active for {ClearSkiesDuration}s, wind angle {windAngle:F0}°");
        }

        // ── Water walk ritual ───────────────────────────────────────────────

        internal static void ActivateWaterWalk(Player player, string message = "The sea grows still beneath your feet.", float mult = 1f)
        {
            WaterWalkExpiry = Time.time + WaterWalkDuration * mult;
            BroadcastWind(0f, 0f);
            var se = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_WaterWalk") ?? WaterWalkSE;
            if (se != null) player.GetSEMan().AddStatusEffect(se, true);
            player.Message(MessageHud.MessageType.Center, message);
        }

        // ── Giant ritual ────────────────────────────────────────────────────

        // Bountiful: a purely client-side blessing on the local player — doubles Pickable yields (berries,
        // mushrooms, crops) and cauldron crafting output while active. Both resolve on the local player's
        // client, so a local Time.time expiry is all we need (no ZDO/server sync). Creatures/trees/ore are
        // intentionally out of scope.
        internal static SE_Bountiful BountifulSE;

        internal static void ActivateBountiful(Player player, string message, float mult = 1f)
        {
            float duration = BountifulDuration * mult;
            BountifulExpiry = Time.time + duration;
            // visible status indicator (fish icon + "Bountiful" + countdown)
            if (BountifulSE == null)
            {
                BountifulSE = ScriptableObject.CreateInstance<SE_Bountiful>();
                BountifulSE.name   = "SE_Bountiful";
                BountifulSE.m_name  = "Bountiful";
                BountifulSE.m_tooltip = "The gods bless your bounty.";
            }
            BountifulSE.m_ttl = duration;
            player.GetSEMan().AddStatusEffect(BountifulSE, resetTime: true);
            player.Message(MessageHud.MessageType.Center, message);
        }

        internal static bool BountifulActive => BountifulExpiry > 0f && Time.time < BountifulExpiry;

        internal static void ActivateGiant(Player player, string message = "The mountain answers. You are vast.", float mult = 1f)
        {
            float duration = (Cfg.Rituals.Items.GetValueOrDefault("giant")?.Duration ?? 180f) * mult;
            GiantExpiry = Time.time + duration;
            GiantTargetScale = GiantScale;
            player.GetComponent<ZNetView>()?.GetZDO()?.Set("ath_scale", GiantScale);
            player.m_maxCarryWeight += GiantCarryBonus;
            var se = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_Giant") ?? GiantSE;
            if (se != null) { se.m_ttl = duration; player.GetSEMan().AddStatusEffect(se, true); }
            ApplyGiantSpeed(player);
            var unarmed = player.m_unarmedWeapon?.m_itemData?.m_shared;
            if (unarmed != null)
            {
                _origUnarmedDmg    = unarmed.m_damages;
                _origUnarmedTier   = (short)unarmed.m_toolTier;
                _origAttackRange   = unarmed.m_attack.m_attackRange;
                _origAttackHeight  = unarmed.m_attack.m_attackHeight;
                _origAttackOffset  = unarmed.m_attack.m_attackOffset;
                unarmed.m_damages.m_blunt   = 200f;
                unarmed.m_damages.m_chop    = 200f;
                unarmed.m_damages.m_pickaxe = 200f;
                unarmed.m_toolTier          = (short)100;
                unarmed.m_attack.m_attackRange  = _origAttackRange  * GiantScale;
                unarmed.m_attack.m_attackHeight = _origAttackHeight * GiantScale;
                unarmed.m_attack.m_attackOffset = _origAttackOffset * GiantScale;
            }
            VdsSwimSuppressor.Suppress();
            BroadcastEnv("WarmSnow", "WarmSnow");
            player.Message(MessageHud.MessageType.Center, message);
        }

        internal static void ApplyGiantSpeed(Player player)
        {
            if (GiantSpeedApplied) return;
            player.m_walkSpeed   *= GiantWalkMult;
            player.m_runSpeed    *= GiantRunMult;
            player.m_swimSpeed   *= GiantWalkMult;
            player.m_jumpForce   *= GiantJumpMult;
            _origAutoPickupRange      = player.m_autoPickupRange;
            player.m_autoPickupRange  = 0f;
            _origSwimDepth            = player.m_swimDepth;
            player.m_swimDepth        = _origSwimDepth * GiantScale;
            GiantSpeedApplied = true;
            player.Message(MessageHud.MessageType.TopLeft, "Auto-pickup disabled while giant.");
        }

        internal static void RemoveGiantSpeed(Player player)
        {
            if (!GiantSpeedApplied) return;
            player.m_walkSpeed   /= GiantWalkMult;
            player.m_runSpeed    /= GiantRunMult;
            player.m_swimSpeed   /= GiantWalkMult;
            player.m_jumpForce   /= GiantJumpMult;
            player.m_autoPickupRange  = _origAutoPickupRange;
            player.m_swimDepth        = _origSwimDepth;
            GiantSpeedApplied = false;
        }

        internal static void DeactivateGiant(Player player)
        {
            GiantExpiry = 0f;
            GiantTargetScale = 1f;
            player.GetComponent<ZNetView>()?.GetZDO()?.Set("ath_scale", 1f);
            RemoveGiantSpeed(player);
            var unarmedShared = player.m_unarmedWeapon?.m_itemData?.m_shared;
            if (unarmedShared != null)
            {
                unarmedShared.m_damages  = _origUnarmedDmg;
                unarmedShared.m_toolTier = _origUnarmedTier;
                unarmedShared.m_attack.m_attackRange  = _origAttackRange;
                unarmedShared.m_attack.m_attackHeight = _origAttackHeight;
                unarmedShared.m_attack.m_attackOffset = _origAttackOffset;
            }
            player.m_maxCarryWeight = Mathf.Max(player.m_maxCarryWeight - GiantCarryBonus, 300f);
            player.GetSEMan().RemoveStatusEffect(GiantSE?.NameHash() ?? 0);
            VdsSwimSuppressor.Restore();
            if (EnvMan.instance?.m_debugEnv == "WarmSnow") EnvMan.instance.m_debugEnv = "Rain";
            GiantRainExpiry = Time.time + 600f;
            player.Message(MessageHud.MessageType.TopLeft, "You return to mortal scale.");
        }

        // ── Burden ritual ───────────────────────────────────────────────────

        internal static void ActivateBurden(Player player, string message, float mult = 1f)
        {
            float duration = (Cfg.Rituals.Items.GetValueOrDefault("burden")?.Duration ?? 60f) * mult;
            BurdenExpiry = Time.time + duration;
            player.m_maxCarryWeight += BurdenCarryBonus;
            var se = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_Burden") ?? BurdenSE;
            if (se != null) { se.m_ttl = duration; player.GetSEMan().AddStatusEffect(se, true); }
            player.Message(MessageHud.MessageType.Center, message);
        }

        internal static void DeactivateBurden(Player player)
        {
            BurdenExpiry = 0f;
            player.m_maxCarryWeight = Mathf.Max(player.m_maxCarryWeight - BurdenCarryBonus, 300f);
            player.GetSEMan().RemoveStatusEffect(BurdenSE?.NameHash() ?? 0);
            player.Message(MessageHud.MessageType.TopLeft, "The burden lifts.");
        }

        // ── Ward bubble ritual ───────────────────────────────────────────────
        // Applies SE_Shield to all nearby players. Replication is trivial — each client
        // applies the SE to their own local player via the Pilgrim_ShieldBubble RPC.

        internal const string ShieldBubbleRPC = "Pilgrim_ShieldBubble";

        internal static void RegisterShieldBubbleRPC()
        {
            ZRoutedRpc.instance.Register<float>(ShieldBubbleRPC, (long sender, float duration) =>
            {
                var p = Player.m_localPlayer;
                if (p == null) return;
                ApplyShieldBubble(p, duration);
            });
        }

        internal static void ApplyShieldBubble(Player player, float duration)
        {
            // SE_Shield lives on the StaffShield item, not in ObjectDB.m_StatusEffects
            var se = ShieldBubbleSE;
            if (se == null)
            {
                var staff = ObjectDB.instance?.GetItemPrefab("StaffShield")?.GetComponent<ItemDrop>();
                se = staff?.m_itemData?.m_shared?.m_attackStatusEffect as SE_Shield
                  ?? staff?.m_itemData?.m_shared?.m_equipStatusEffect as SE_Shield;
                if (se == null) { Log.LogWarning("[Pilgrim] SE_Shield not found on StaffShield"); return; }
                se.m_ttlPerItemLevel = 0;
                ShieldBubbleSE = se;
            }
            se.m_ttl          = duration;
            se.m_absorbDamage = 100f;
            player.GetSEMan().AddStatusEffect(se, resetTime: true);
            ShieldBubbleExpiry = Time.time + duration;

            TweakPlayerBubble(player);
        }

        private static void TweakPlayerBubble(Player player)
        {
            ((MonoBehaviour)plugin).StartCoroutine(TweakPlayerBubbleRoutine(player));
        }

        private static System.Collections.IEnumerator FlashPieces(List<GameObject> pieces)
        {
            var wait = new WaitForSeconds(0.4f);
            for (int pulse = 0; pulse < 5; pulse++)
            {
                // Save original colors and set green
                var saved = new List<(Renderer r, Color[] cols)>();
                foreach (var go in pieces)
                {
                    if (go == null) continue;
                    foreach (var r in go.GetComponentsInChildren<Renderer>())
                    {
                        var orig = new Color[r.materials.Length];
                        for (int i = 0; i < r.materials.Length; i++) orig[i] = r.materials[i].color;
                        saved.Add((r, orig));
                        foreach (var m in r.materials) if (m.HasProperty("_Color")) m.color = new Color(0f, 1f, 0.2f, m.color.a);
                    }
                }
                yield return wait;
                // Restore
                foreach (var (r, cols) in saved)
                {
                    if (r == null) continue;
                    for (int i = 0; i < r.materials.Length && i < cols.Length; i++)
                        if (r.materials[i].HasProperty("_Color")) r.materials[i].color = cols[i];
                }
                yield return wait;
            }
        }

        private static System.Collections.IEnumerator TweakPlayerBubbleRoutine(Player player)
        {
            yield return null; // one frame for SE startEffects to instantiate
            bool found = false;
            foreach (var r in player.GetComponentsInChildren<Renderer>(includeInactive: true))
            {
                if (r.gameObject.name != "Sphere") continue;
                found = true;
                r.transform.localScale = new Vector3(3f, 3f, 3f);
                r.material.color = new Color(0.6f, 0f, 1f, 0.15f);
                Log.LogInfo($"[Pilgrim] Bubble tweaked: shader={r.material.shader?.name} color={r.material.color}");
            }
            if (!found) Log.LogWarning("[Pilgrim] TweakPlayerBubble: Sphere not found on player");
        }

        internal static void ActivateWard(Player player, Fireplace fp, string message, float mult = 1f)
        {
            float duration = (Cfg.Rituals.Items.GetValueOrDefault("ward_bubble")?.Duration ?? 120f) * mult;
            const float radius = 20f;

            // Apply locally
            ApplyShieldBubble(player, duration);

            // Broadcast to all other players within radius
            foreach (var peer in ZNet.instance?.GetPeers() ?? new System.Collections.Generic.List<ZNetPeer>())
            {
                var peerPos = peer.GetRefPos();
                if (Vector3.Distance(fp.transform.position, peerPos) <= radius)
                    ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, ShieldBubbleRPC, duration);
            }

            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Shield bubble applied to nearby players for {duration}s");
        }

        internal static void TickWard() { } // no-op, SE_Shield self-expires

        // ── Campfire ward ritual ─────────────────────────────────────────────
        // Spawns an EffectArea.Type.NoMonsters sphere at the campfire so enemies
        // cannot enter or target anything inside. Pure local physics — no ZNetView
        // needed because MonsterAI runs on whichever machine owns the creature,
        // and we broadcast the position via RPC so every machine gets its own copy.

        private static Material? s_wardSphereMat;
        private static Material? GetWardSphereMat()
        {
            if (s_wardSphereMat != null) return s_wardSphereMat;
            // shield (Particles/Standard Unlit2) from fx_guardstone_activate — double-sided, transparent, purpose-built for ward visuals
            var prefab = ZNetScene.instance?.GetPrefab("fx_guardstone_activate");
            if (prefab == null) return null;
            foreach (var r in prefab.GetComponentsInChildren<Renderer>(true))
                if (r.sharedMaterial?.name == "shield")
                { s_wardSphereMat = r.sharedMaterial; break; }
            return s_wardSphereMat;
        }

        internal const string CampfireWardRPC       = "Pilgrim_CampfireWard";
        internal const string CampfireWardCancelRPC  = "Pilgrim_CampfireWardCancel";
        internal const float  CampfireWardRadius = 10f;

        internal static void RegisterCampfireWardRPC()
        {
            ZRoutedRpc.instance.Register<Vector3, float>(CampfireWardRPC, (long sender, Vector3 pos, float duration) =>
            {
                SpawnCampfireWard(pos, duration, countdownFor: null);
            });
            ZRoutedRpc.instance.Register(CampfireWardCancelRPC, (long sender) =>
            {
                CampfireWardExpiry = 0f;
                if (ActiveCampfireWard != null) { Object.Destroy(ActiveCampfireWard); ActiveCampfireWard = null; }
            });
        }

        internal static void ActivateCampfireWard(Player player, Fireplace fp, string message, float duration)
        {
            var pos = fp.transform.position;
            SpawnCampfireWard(pos, duration, countdownFor: player);
            foreach (var peer in ZNet.instance?.GetPeers() ?? new System.Collections.Generic.List<ZNetPeer>())
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, CampfireWardRPC, pos, duration);
            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Campfire ward raised at {pos} for {duration}s");
        }

        internal static void SpawnCampfireWard(Vector3 pos, float duration, Player? countdownFor)
        {
            // Build the ward root inactive so EffectArea.OnEnable sees m_type before registering
            var root = new GameObject("Pilgrim_CampfireWard");
            root.SetActive(false);
            root.transform.position = pos;

            var col = root.AddComponent<SphereCollider>();
            col.radius    = CampfireWardRadius;
            col.isTrigger = true;

            var ea   = root.AddComponent<EffectArea>();
            ea.m_type = EffectArea.Type.NoMonsters;

            // Visual — primitive sphere with the guard_stone inrange_material,
            // which is designed exactly for showing a ward area (Particles/Standard Unlit2,
            // double-sided by default, tintable)
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            Object.Destroy(sphere.GetComponent<Collider>());
            sphere.transform.SetParent(root.transform);
            sphere.transform.localPosition = Vector3.zero;
            sphere.transform.localScale    = Vector3.one * (CampfireWardRadius * 2f);
            var rend = sphere.GetComponent<Renderer>();
            var wardMat = GetWardSphereMat();
            if (wardMat != null)
            {
                var mat = new Material(wardMat);
                mat.SetInt("_Cull", 0);
                mat.color = new Color(0.55f, 0f, 1f, 0.10f);
                if (mat.HasProperty("_TintColor")) mat.SetColor("_TintColor", new Color(0.55f, 0f, 1f, 0.15f));
                Log.LogInfo($"[Pilgrim] Ward sphere: shader={mat.shader?.name} cull={mat.GetInt("_Cull")} color={mat.color}");
                rend.material = mat;
            }
            else Log.LogWarning("[Pilgrim] fireplace_ash_glowing_purple not found on MountainKit_brazier_purple");
            rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rend.receiveShadows    = false;

            root.SetActive(true);
            Object.Destroy(root, duration);
            if (countdownFor != null)
            {
                ActiveCampfireWard     = root;
                ActiveCampfireWardRend = rend;
                CampfireWardExpiry = Time.time + duration;
                Log.LogInfo($"[Pilgrim] CampfireWardExpiry set to {CampfireWardExpiry:F1} (now={Time.time:F1})");
                ((MonoBehaviour)plugin).StartCoroutine(WardCountdown(countdownFor, duration));
            }
        }

        private static System.Collections.IEnumerator WardCountdown(Player player, float duration)
        {
            float remaining = duration;
            while (remaining > 0f)
            {
                if (CampfireWardExpiry <= 0f) yield break; // relinquished
                player.Message(MessageHud.MessageType.TopLeft, $"Ward: {Mathf.CeilToInt(remaining)}s");
                yield return new WaitForSeconds(1f);
                remaining -= 1f;
            }
            player.Message(MessageHud.MessageType.TopLeft, "The ward fades.");
        }

        // ── Structure BFS (shared by pilgrim_inspect and repair ritual) ──────────

        internal static HashSet<WearNTear> FloodFillStructure(WearNTear seed, float stepRadius = 5f)
        {
            var visited = new HashSet<WearNTear>();
            var queue   = new Queue<WearNTear>();
            visited.Add(seed);
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                foreach (var col in Physics.OverlapSphere(current.transform.position, stepRadius))
                {
                    var neighbor = col.GetComponentInParent<WearNTear>();
                    if (neighbor != null && neighbor.GetComponent<Piece>() != null && visited.Add(neighbor))
                        queue.Enqueue(neighbor);
                }
            }
            return visited;
        }

        // ── Seek deer ritual ─────────────────────────────────────────────────

        internal static bool ActivateHunt(HuntDef def, Player player, Fireplace fp, string message)
        {
            var wg = WorldGenerator.instance;
            if (wg == null) { player.Message(MessageHud.MessageType.Center, "The wilds do not answer."); return false; }

            float targetDist = Cfg.Rituals.Items.GetValueOrDefault(def.Key)?.Distance ?? def.DefaultDistance;
            if (targetDist <= 0f) targetDist = def.DefaultDistance;

            Vector3 origin = player.transform.position;
            const int samples = 24;
            Vector3 spawnPos = Vector3.zero;
            bool found = false;

            float angleOffset = UnityEngine.Random.value * Mathf.PI * 2f;
            for (int i = 0; i < samples; i++)
            {
                float angle = angleOffset + (i / (float)samples) * Mathf.PI * 2f;
                float dist  = targetDist + UnityEngine.Random.Range(-20f, 20f);
                float cx = origin.x + Mathf.Cos(angle) * dist;
                float cz = origin.z + Mathf.Sin(angle) * dist;
                if (wg.GetBiome(cx, cz) != def.Biome) continue;
                float cy;
                if (def.Biome == Heightmap.Biome.Ocean)
                    cy = 1f;
                else
                {
                    cy = ZoneSystem.instance?.GetSolidHeight(new Vector3(cx, 0f, cz)) ?? origin.y;
                    if (cy < -100f || cy > 2000f) cy = origin.y;
                    cy += 0.5f;
                }
                spawnPos = new Vector3(cx, cy, cz);
                found = true;
                break;
            }

            if (!found) { player.Message(MessageHud.MessageType.Center, $"You are too far from the {def.Biome}."); return false; }

            var creature = ZNetScene.instance?.GetPrefab(def.Prefab);
            if (creature == null) { Log.LogWarning($"[Pilgrim] Hunt prefab not found: {def.Prefab}"); return false; }

            var spawned = Object.Instantiate(creature, spawnPos, Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f));

            var rf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

            spawned.transform.localScale = Vector3.one * def.Scale;
            var spawnedZv = spawned.GetComponent<ZNetView>();
            if (spawnedZv != null && spawnedZv.IsValid())
            {
                spawnedZv.GetZDO().Set("scale", def.Scale);
                spawnedZv.GetZDO().Set(ZDOVars.s_level, 2); // 1 star
            }
            spawned.GetComponent<Character>()?.SetLevel(2);

            // Idle AI — clear flee/alert state
            var animalAi = spawned.GetComponent<AnimalAI>();
            if (animalAi != null)
            {
                typeof(AnimalAI).GetMethod("SetAlerted", rf)?.Invoke(animalAi, new object[] { false });
                typeof(AnimalAI).GetField("m_fleeTarget", rf)?.SetValue(animalAi, null);
            }
            var baseAi = spawned.GetComponent<BaseAI>();
            if (baseAi != null)
                typeof(BaseAI).GetMethod("SetAlerted", rf)?.Invoke(baseAi, new object[] { false });

            // Crows point the way
            Vector3 dir = (spawnPos - origin);
            dir.y = 0f;
            dir.Normalize();
            BroadcastBird(dir);

            float actualDist = Vector3.Distance(origin, spawnPos);
            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Hunt {def.Prefab} spawned at {spawnPos} ({actualDist:F0}m, scale {def.Scale:F1}x)");
            return true;
        }

        // ── Repair ritual ────────────────────────────────────────────────────

        internal static void ActivateRepair(Player player, Fireplace fp, string message)
        {
            var seed = Physics.OverlapSphere(player.transform.position, 5f)
                .Select(c => c.GetComponentInParent<WearNTear>())
                .Where(w => w != null && w.GetComponent<Piece>() != null)
                .OrderBy(w => Vector3.Distance(w.transform.position, player.transform.position))
                .FirstOrDefault();

            if (seed == null)
            {
                player.Message(MessageHud.MessageType.Center, "No structure nearby to mend.");
                return;
            }

            var pieces = FloodFillStructure(seed);
            int count = 0;
            foreach (var wnt in pieces)
            {
                var zv = wnt.GetComponent<ZNetView>();
                if (zv == null || !zv.IsValid()) continue;
                // Claim ownership first — in co-op, pieces built by other players aren't owned by
                // the caster, and Repair() writes health to the ZDO which requires ownership.
                zv.ClaimOwnership();
                if (wnt.Repair()) count++;
            }
            player.Message(MessageHud.MessageType.Center, $"{message} ({count}/{pieces.Count} pieces)");
            Log.LogInfo($"[Pilgrim] Repair ritual: seed={seed.gameObject.name} flood={pieces.Count} repaired={count}");
        }

        // ── Tar moat ritual ───────────────────────────────────────────────────

        // ── Structure ritual system ──────────────────────────────────────────
        // Shared by tar_moat and fire_wall: scan build pieces connected to the
        // campfire, project to terrain, place a prefab at each point, and apply
        // a status effect to any character standing in the footprint.
        // Only the ritual caster spawns ZNet objects (they replicate automatically).
        // An RPC sends positions + duration + seHash to each peer so they run the
        // tick coroutine locally — each client applies the SE to characters it owns.

        internal const string StructureRitualRPC = "Pilgrim_StructureRitual";
        internal static readonly HashSet<string> StructureRitualKeys = new HashSet<string> { "tar_moat", "fire_wall" };

        internal static void RegisterStructureRitualRPC()
        {
            ZRoutedRpc.instance.Register<ZPackage>(StructureRitualRPC, (long sender, ZPackage pkg) =>
            {
                int count = pkg.ReadInt();
                var positions = new List<Vector3>(count);
                for (int i = 0; i < count; i++) positions.Add(pkg.ReadVector3());
                float duration    = pkg.ReadSingle();
                int seHash        = pkg.ReadInt();
                float fireDamage  = pkg.ReadSingle();
                string vfxPrefab  = pkg.ReadString();
                float vfxScale    = pkg.ReadSingle();
                string vfxPrefab2 = pkg.ReadString();
                var tint = new Color(pkg.ReadSingle(), pkg.ReadSingle(), pkg.ReadSingle(), pkg.ReadSingle());
                float lightMult    = pkg.ReadSingle();
                float smokeInterval = pkg.ReadSingle();

                Plugin.plugin.StartCoroutine(StructureRitualTick(positions, duration, seHash, fireDamage,
                    vfxPrefab, vfxScale: vfxScale, tint: tint, lightMult: lightMult, vfxPrefabName2: vfxPrefab2,
                    smokeInterval: smokeInterval));
            });
        }

        internal const bool StructureRitualDebug = true;

        // BFS through physically-connected WearNTear pieces starting from seed.
        // Adjacency radius is derived per-piece from collider extents so beams
        // connect end-to-end. Returns terrain-projected points; also outputs the
        // raw visited piece set for debug flashing.
        internal static List<Vector3> GetStructureFootprint(IEnumerable<WearNTear> seeds, out HashSet<WearNTear> visited, float spacing = 2f)
        {
            const float snapTol = 0.35f;
            visited = new HashSet<WearNTear>();
            var queue = new Queue<WearNTear>();
            foreach (var s in seeds)
                if (visited.Add(s)) queue.Enqueue(s);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var piece = current.GetComponent<Piece>();
                if (piece == null) continue;
                var snapPoints = new List<Transform>();
                piece.GetSnapPoints(snapPoints);
                foreach (var sp in snapPoints)
                {
                    var spPos = sp.position;
                    foreach (var col in Physics.OverlapSphere(spPos, snapTol + 0.5f))
                    {
                        var nb = col.GetComponentInParent<WearNTear>();
                        if (nb == null || nb == current || !visited.Add(nb)) continue;
                        var nbPiece = nb.GetComponent<Piece>();
                        if (nbPiece == null
                            || nb.GetComponent<CraftingStation>() != null
                            || nb.GetComponent<StationExtension>() != null)
                        { visited.Remove(nb); continue; }
                        var nbSnaps = new List<Transform>();
                        nbPiece.GetSnapPoints(nbSnaps);
                        bool snapped = false;
                        float bestDist = float.MaxValue;
                        foreach (var nbSp in nbSnaps)
                        {
                            float d = Vector3.Distance(nbSp.position, spPos);
                            if (d < bestDist) bestDist = d;
                            if (d <= snapTol) { snapped = true; break; }
                        }
                        if (snapped)
                        {
                            Log.LogInfo($"[Pilgrim] BFS: '{current.gameObject.name}'→'{nb.gameObject.name}' snap dist={bestDist:F3}m at {spPos:F1}");
                            queue.Enqueue(nb);
                        }
                        else visited.Remove(nb);
                    }
                }
            }

            var result = new List<Vector3>();
            foreach (var wnt in visited)
            {
                var col = wnt.GetComponentInChildren<Collider>();
                if (col == null)
                {
                    result.Add(wnt.transform.position);
                    continue;
                }
                var bounds = col.bounds;
                float sx = bounds.size.x, sz = bounds.size.z;
                if (sx <= spacing && sz <= spacing)
                {
                    result.Add(bounds.center);
                }
                else
                {
                    Vector3 axis; float len;
                    if (sx >= sz) { axis = Vector3.right; len = sx; }
                    else          { axis = Vector3.forward; len = sz; }
                    int steps = Mathf.Max(1, Mathf.RoundToInt(len / spacing));
                    Vector3 start = bounds.center - axis * (len * 0.5f);
                    for (int i = 0; i <= steps; i++)
                        result.Add(start + axis * (i / (float)steps * len));
                }
            }
            return result;
        }

        internal static List<GameObject> SpawnPrefabsAt(IEnumerable<Vector3> positions, string prefabName, float scaleMin = 1f, float scaleMax = 1f)
        {
            var result = new List<GameObject>();
            var prefab = ZNetScene.instance?.GetPrefab(prefabName);
            if (prefab == null) { Log.LogWarning($"[Pilgrim] Prefab not found: {prefabName}"); return result; }
            bool varyScale = scaleMax > scaleMin;
            foreach (var pos in positions)
            {
                var go = Object.Instantiate(prefab, pos, Quaternion.identity);
                if (varyScale) go.transform.localScale = Vector3.one * UnityEngine.Random.Range(scaleMin, scaleMax);
                result.Add(go);
            }
            return result;
        }

        private static GameObject? s_smokePrefab;
        internal static GameObject? GetSmokePrefab()
        {
            if (s_smokePrefab != null) return s_smokePrefab;
            // Grab from any live SmokeSpawner in the scene (campfire, torch, etc.)
            var spawner = Object.FindObjectOfType<SmokeSpawner>();
            s_smokePrefab = spawner?.m_smokePrefab;
            if (s_smokePrefab != null)
                Log.LogInfo($"[Pilgrim] Smoke prefab: {s_smokePrefab.name}");
            else
                Log.LogWarning("[Pilgrim] No SmokeSpawner found in scene — no smoke");
            return s_smokePrefab;
        }

        internal static void TintVfx(GameObject go, Color tint, float lightMult)
        {
            if (tint.a > 0f)
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                {
                    var main = ps.main;
                    main.startColor = new ParticleSystem.MinMaxGradient(tint);
                }
            if (lightMult != 1f)
                foreach (var light in go.GetComponentsInChildren<Light>(true))
                    light.intensity *= lightMult;
        }

        internal static Vector3 ProjectToTerrain(Vector3 pos)
        {
            int mask = LayerMask.GetMask("terrain");
            if (Physics.Raycast(new Vector3(pos.x, pos.y + 10f, pos.z), Vector3.down, out var hit, 25f, mask))
                return new Vector3(pos.x, hit.point.y + 0.05f, pos.z);
            float h = ZoneSystem.instance?.GetSolidHeight(pos) ?? pos.y;
            return new Vector3(pos.x, h + 0.05f, pos.z);
        }

        internal static void RefillTrench(IEnumerable<Vector3> positions, float radius)
        {
            foreach (var pos in positions)
            {
                var comp = TerrainComp.FindTerrainCompiler(pos);
                if (comp == null) continue;
                var go = new GameObject("Pilgrim_TrenchFill");
                go.transform.position = pos; // pos.y = original surface captured before digging
                var op = go.AddComponent<TerrainOp>();
                op.m_settings.m_level       = true;
                op.m_settings.m_levelRadius = radius * 1.15f;
                op.m_settings.m_levelOffset = 0f;
                op.m_settings.m_square      = false;
                comp.ApplyOperation(op);
                Object.Destroy(go);
            }
            Log.LogInfo($"[Pilgrim] RefillTrench: restored {positions.Count()} points");
        }

        internal static void DigTrench(IEnumerable<Vector3> positions, float radius = 0.5f, float depth = 0.25f)
        {
            foreach (var pos in positions)
            {
                var comp = TerrainComp.FindTerrainCompiler(pos);
                if (comp == null) continue;
                var go = new GameObject("Pilgrim_TrenchOp");
                go.transform.position = pos;
                var op = go.AddComponent<TerrainOp>();
                op.m_settings.m_level      = true;
                op.m_settings.m_levelRadius = radius;
                op.m_settings.m_levelOffset = -depth;
                op.m_settings.m_square      = false;
                op.m_settings.m_smooth      = true;
                op.m_settings.m_smoothRadius = radius * 1.5f;
                op.m_settings.m_smoothPower  = 2f;
                comp.ApplyOperation(op);
                Object.Destroy(go);
                Log.LogInfo($"[Pilgrim] DigTrench at {pos:F1} r={radius} d={depth}");
            }
        }

        internal static void ActivateStructureRitual(
            Player player, Fireplace fp,
            string? netPrefabName, string? vfxPrefabName,
            int seHash, float fireDamage, float duration,
            string logLabel, string message, string? indicator = null,
            float spacing = 2f, bool projectToTerrain = false, float xzNoise = 0f,
            float netScaleMin = 1f, float netScaleMax = 1f, float vfxScale = 1f,
            bool digTrench = false, float trenchRadius = 0.5f, float trenchDepth = 0.25f,
            Color tint = default, float lightMult = 1f, string? vfxPrefabName2 = null,
            int netPrefabMax = 0, float smokeInterval = 0f, bool consumeStructure = false,
            bool refillTrench = false)
        {
            // Seed: pieces physically touching this campfire. Campfires have no snap points
            // themselves, so we use a tight spatial grab as the first layer only. The BFS
            // then expands strictly through snap-point connections, so only a freestanding
            // structure snapped to itself (not to the base) will be captured.
            var fpPos = fp.transform.position;
            var seeds = Physics.OverlapSphere(fpPos, 2f)
                .Select(c => c.GetComponentInParent<WearNTear>())
                .Where(w => w != null && w.gameObject != fp.gameObject
                         && Vector3.Distance(w.transform.position, fpPos) <= 2f
                         && w.GetComponent<Piece>()?.m_category != Piece.PieceCategory.Crafting)
                .Distinct()
                .ToList();
            if (seeds.Count == 0)
            {
                player.Message(MessageHud.MessageType.Center, "No structure found at the fire.");
                return;
            }
            Log.LogInfo($"[Pilgrim] {logLabel}: fire at {fp.transform.position:F1}, {seeds.Count} seed(s):");
            foreach (var s in seeds)
                Log.LogInfo($"[Pilgrim]   seed '{s.gameObject.name}' at {s.transform.position:F1}  dist={Vector3.Distance(s.transform.position, fp.transform.position):F2}m");
            var positions = GetStructureFootprint(seeds, out var visitedPieces, spacing);
            Log.LogInfo($"[Pilgrim] {logLabel}: {visitedPieces.Count} pieces → {positions.Count} footprint points");
            foreach (var p in visitedPieces)
                Log.LogInfo($"[Pilgrim]   piece '{p.gameObject.name}' at {p.transform.position:F1}");

            if (consumeStructure)
            {
                foreach (var wnt in visitedPieces)
                {
                    var zv = wnt.GetComponent<ZNetView>();
                    if (zv != null && zv.IsValid()) ZNetScene.instance.Destroy(wnt.gameObject);
                    else Object.Destroy(wnt.gameObject);
                }
                Log.LogInfo($"[Pilgrim] {logLabel}: consumed {visitedPieces.Count} structure pieces");
            }

            // Apply XZ noise then terrain projection
            for (int i = 0; i < positions.Count; i++)
            {
                var pt = positions[i];
                if (xzNoise > 0f)
                    pt += new Vector3(UnityEngine.Random.Range(-xzNoise, xzNoise), 0f, UnityEngine.Random.Range(-xzNoise, xzNoise));
                if (projectToTerrain)
                    pt = ProjectToTerrain(pt);
                positions[i] = pt;
            }

            if (digTrench)
                DigTrench(positions, trenchRadius, trenchDepth);

            if (StructureRitualDebug)
                Plugin.plugin.StartCoroutine(FlashPieces(visitedPieces.Select(w => w.gameObject).ToList()));

            // Networked objects — caster spawns, ZDOs replicate to all clients automatically.
            IEnumerable<Vector3> netPositions = positions;
            if (netPrefabMax > 0 && positions.Count > netPrefabMax)
            {
                var sampled = new List<Vector3>(netPrefabMax);
                for (int i = 0; i < netPrefabMax; i++)
                    sampled.Add(positions[i * positions.Count / netPrefabMax]);
                netPositions = sampled;
            }
            List<GameObject>? netSpawned = netPrefabName != null
                ? SpawnPrefabsAt(netPositions, netPrefabName, netScaleMin, netScaleMax) : null;
            if (netSpawned != null && (tint.a > 0f || lightMult != 1f))
                foreach (var go in netSpawned) TintVfx(go, tint, lightMult);

            var pkg = new ZPackage();
            pkg.Write(positions.Count);
            foreach (var p in positions) pkg.Write(p);
            pkg.Write(duration);
            pkg.Write(seHash);
            pkg.Write(fireDamage);
            pkg.Write(vfxPrefabName ?? "");
            pkg.Write(vfxScale);
            pkg.Write(vfxPrefabName2 ?? "");
            pkg.Write(tint.r); pkg.Write(tint.g); pkg.Write(tint.b); pkg.Write(tint.a);
            pkg.Write(lightMult);
            pkg.Write(smokeInterval);
            foreach (var peer in ZNet.instance?.GetPeers() ?? new System.Collections.Generic.List<ZNetPeer>())
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, StructureRitualRPC, pkg);

            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] {logLabel} raised at {fp.transform.position} ({positions.Count} points)");
            var vfxSnapshot      = new List<GameObject>(); // populated inside tick, referenced by cleanup
            var netSnapshot      = netSpawned;
            var posSnapshot      = refillTrench ? new List<Vector3>(positions) : null;
            float snapTrenchRad  = trenchRadius;
            ActiveStructureRitualCleanup = () =>
            {
                foreach (var go in vfxSnapshot) if (go != null) Object.Destroy(go);
                if (netSnapshot != null)
                    foreach (var go in netSnapshot)
                    {
                        if (go == null) continue;
                        var zv = go.GetComponent<ZNetView>();
                        if (zv != null && zv.IsValid()) ZNetScene.instance.Destroy(go);
                        else Object.Destroy(go);
                    }
                if (posSnapshot != null) RefillTrench(posSnapshot, snapTrenchRad);
            };
            ActiveStructureRitual = Plugin.plugin.StartCoroutine(
                StructureRitualTick(positions, duration, seHash, fireDamage, vfxPrefabName, netSpawned, indicator, vfxSnapshot, vfxScale, tint, lightMult, vfxPrefabName2, smokeInterval));
        }

        private static System.Collections.IEnumerator StructureRitualTick(
            List<Vector3> positions, float duration, int seHash, float fireDamage,
            string? vfxPrefabName = null, List<GameObject>? netSpawned = null,
            string? indicator = null, List<GameObject>? vfxSnapshot = null, float vfxScale = 1f,
            Color tint = default, float lightMult = 1f, string? vfxPrefabName2 = null, float smokeInterval = 0f)
        {
            var tick      = new WaitForSeconds(0.5f);
            float elapsed = 0f;
            float remaining = duration;
            int charMask  = LayerMask.GetMask("character", "character_net", "character_ghost");
            const float hitRadius = 1.5f;
            // Spawn local VFX once — tracked for cleanup at end
            var activeVfx = vfxSnapshot ?? new List<GameObject>();
            bool hasTint = tint.a > 0f || lightMult != 1f;
            if (!string.IsNullOrEmpty(vfxPrefabName))
            {
                var prefab = ZNetScene.instance?.GetPrefab(vfxPrefabName);
                if (prefab != null)
                    foreach (var pos in positions)
                    {
                        var go = Object.Instantiate(prefab, pos, Quaternion.identity);
                        if (vfxScale != 1f) go.transform.localScale = Vector3.one * UnityEngine.Random.Range(vfxScale, vfxScale * 1.35f);
                        if (hasTint) TintVfx(go, tint, lightMult);
                        activeVfx.Add(go);
                    }
            }
            if (!string.IsNullOrEmpty(vfxPrefabName2))
            {
                var prefab2 = ZNetScene.instance?.GetPrefab(vfxPrefabName2);
                if (prefab2 != null)
                    foreach (var pos in positions)
                        activeVfx.Add(Object.Instantiate(prefab2, pos, Quaternion.identity));
            }
            if (indicator != null)
                Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, $"{indicator}: {(int)remaining}s");
            float nextSmoke = smokeInterval > 0f ? smokeInterval : float.MaxValue;
            while (elapsed < duration)
            {
                yield return tick;
                elapsed    += 0.5f;
                remaining  -= 0.5f;
                if (indicator != null && (int)remaining % 10 == 0 && remaining > 0f)
                    Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, $"{indicator}: {(int)remaining}s");

                nextSmoke -= 0.5f;
                if (nextSmoke <= 0f)
                {
                    nextSmoke = smokeInterval;
                    var smokePrefab = GetSmokePrefab();
                    if (smokePrefab != null)
                        foreach (var pos in positions)
                            Object.Instantiate(smokePrefab, pos + Vector3.up * 0.3f, Quaternion.identity);
                }

                if (seHash == 0 && fireDamage <= 0f) continue;
                foreach (var pos in positions)
                foreach (var col in Physics.OverlapSphere(pos, hitRadius, charMask))
                {
                    var ch = col.GetComponentInParent<Character>();
                    if (ch == null) continue;
                    var zv = ch.GetComponent<ZNetView>();
                    if (zv == null || !zv.IsValid() || !zv.IsOwner()) continue;
                    if (seHash != 0)
                        ch.GetSEMan().AddStatusEffect(seHash, resetTime: true);
                    if (fireDamage > 0f)
                    {
                        var hit = new HitData();
                        hit.m_damage.m_fire = fireDamage;
                        hit.m_point = ch.transform.position;
                        hit.m_dir   = Vector3.zero;
                        ch.ApplyDamage(hit, showDamageText: true, triggerEffects: true);
                    }
                }
            }
            // Natural completion — run cleanup and clear tracking
            ActiveStructureRitualCleanup?.Invoke();
            ActiveStructureRitual = null;
            ActiveStructureRitualCleanup = null;
        }

        internal static void ActivateTarMoat(Player player, Fireplace fp, string message)
        {
            float duration = Cfg.Rituals.Items.GetValueOrDefault("tar_moat")?.Duration ?? 60f;
            // spacing=100f → one footprint point per piece center (no length subdivision)
            ActivateStructureRitual(player, fp,
                netPrefabName: "TarLiquid", vfxPrefabName: null,
                seHash: SEMan.s_statusEffectTared, fireDamage: 0f,
                duration, "Tar moat", message, indicator: "Tar moat",
                spacing: 100f, projectToTerrain: true,
                netScaleMin: 0.25f, netScaleMax: 0.35f,
                digTrench: true, trenchRadius: 1.0f, trenchDepth: 2.0f,
                netPrefabMax: 5, consumeStructure: true, refillTrench: true);
        }

        internal static void ActivateFireWall(Player player, Fireplace fp, string message)
        {
            float duration = Cfg.Rituals.Items.GetValueOrDefault("fire_wall")?.Duration ?? 60f;
            ActivateStructureRitual(player, fp,
                netPrefabName: "vfx_Burning", vfxPrefabName: null,
                seHash: SEMan.s_statusEffectBurning, fireDamage: 5f,
                duration, "Fire wall", message, indicator: "Fire wall",
                spacing: 2.5f, projectToTerrain: true, xzNoise: 0.3f,
                netScaleMin: 1.5f, netScaleMax: 2.0f,
                lightMult: 0.2f, smokeInterval: 1.5f, consumeStructure: true);
        }

        // ── Clear mist ritual ────────────────────────────────────────────────

        internal const string ClearMistRPC = "Pilgrim_ClearMist";
        internal const float  ClearMistRadius = 100f;

        internal static void RegisterClearMistRPC()
        {
            ZRoutedRpc.instance.Register<Vector3, float>(ClearMistRPC, (_, pos, duration) =>
                SpawnDemisterLocal(pos, duration));
        }

        internal static void SpawnDemisterLocal(Vector3 pos, float duration)
        {
            // Spawn a stationary demister at the campfire position.
            // ParticleSystemForceField is what ParticleMist reads; Demister registers it in m_instances via OnEnable.
            var root = new GameObject("Pilgrim_Demister");
            root.transform.position = pos;

            var ff = root.AddComponent<ParticleSystemForceField>();
            ff.shape    = ParticleSystemForceFieldShape.Sphere;
            ff.endRange = 5f;
            ff.gravity  = new ParticleSystem.MinMaxCurve(-2f);

            var demister = root.AddComponent<Demister>();
            demister.m_forceField = ff;

            Object.Destroy(root, duration);
            plugin.StartCoroutine(ExpandDemister(ff, 5f, ClearMistRadius, expandTime: 20f));
            Log.LogInfo($"[Pilgrim] Demister spawned at {pos} radius {ClearMistRadius}m for {duration}s");
        }

        private static System.Collections.IEnumerator ExpandDemister(ParticleSystemForceField ff, float from, float to, float expandTime)
        {
            float elapsed = 0f;
            while (elapsed < expandTime && ff != null)
            {
                elapsed += Time.deltaTime;
                ff.endRange = Mathf.Lerp(from, to, elapsed / expandTime);
                yield return null;
            }
            if (ff != null) ff.endRange = to;
        }

        internal static void ActivateClearMist(Player player, Fireplace fp, string message, float mult = 1f)
        {
            float duration = (Cfg.Rituals.Items.GetValueOrDefault("clear_mist")?.Duration ?? 120f) * mult;
            var pos = fp.transform.position;

            SpawnDemisterLocal(pos, duration);

            foreach (var peer in ZNet.instance?.GetPeers() ?? new System.Collections.Generic.List<ZNetPeer>())
                ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, ClearMistRPC, pos, duration);

            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Clear mist ritual at {pos} for {duration}s");
        }

        // ── Corpse seek ritual ───────────────────────────────────────────────

        internal static System.Action<Vector3>? _pendingCorpseCallback;

        internal static void ActivateCorpseSeek(Player player, string message)
        {
            long playerID = Game.instance.GetPlayerProfile().GetPlayerID();

            if (ZNet.instance != null && ZNet.instance.IsServer())
            {
                var pos = FindNewestTombstonePos(playerID);
                CompleteCorpseSeek(player, pos, message);
            }
            else
            {
                _pendingCorpseCallback = pos => CompleteCorpseSeek(player, pos, message);
                ZRoutedRpc.instance.InvokeRoutedRPC("Pilgrim_CorpseSeekRequest", playerID);
            }
        }

        internal static void ActivateTreeStand(Player player, Fireplace fp, string seedPrefab, string message)
        {
            // BFS the structure to collect terrain positions, store in customData for wake
            var fpPos = fp.transform.position;
            var seeds = Physics.OverlapSphere(fpPos, 2f)
                .Select(c => c.GetComponentInParent<WearNTear>())
                .Where(w => w != null && w.gameObject != fp.gameObject
                         && Vector3.Distance(w.transform.position, fpPos) <= 2f
                         && w.GetComponent<Piece>()?.m_category != Piece.PieceCategory.Crafting)
                .Distinct().ToList();
            if (seeds.Count == 0)
            { player.Message(MessageHud.MessageType.Center, "Build a structure around this fire first."); return; }

            GetStructureFootprint(seeds, out var visited);
            var positions = visited.Select(w => ProjectToTerrain(w.transform.position)).ToList();
            // Save piece ZDOIDs for exact destruction on sleep (don't destroy yet — looks bad)
            var zdoIds = visited
                .Select(w => w.GetComponent<ZNetView>())
                .Where(zv => zv != null && zv.IsValid())
                .Select(zv => zv.GetZDO().m_uid)
                .ToList();
            string pieceStr = string.Join("|", zdoIds.Select(id => $"{id.UserID}:{id.ID}"));
            player.m_customData[TreeStandPiecesKey] = pieceStr;
            // Serialize spawn positions as "seedPrefab;x,y,z|x,y,z|..."
            string posStr  = string.Join("|", positions.Select(p => $"{p.x:F2},{p.y:F2},{p.z:F2}"));
            player.m_customData[TreeStandKey] = $"{seedPrefab};{posStr}";
            player.Message(MessageHud.MessageType.Center, message);
        }

        internal static void ActivateRockStand(Player player, Fireplace fp, string message)
        {
            var fpPos = fp.transform.position;
            var seeds = Physics.OverlapSphere(fpPos, 2f)
                .Select(c => c.GetComponentInParent<WearNTear>())
                .Where(w => w != null && w.gameObject != fp.gameObject
                         && Vector3.Distance(w.transform.position, fpPos) <= 2f
                         && w.GetComponent<Piece>()?.m_category != Piece.PieceCategory.Crafting)
                .Distinct().ToList();
            if (seeds.Count == 0)
            { player.Message(MessageHud.MessageType.Center, "Build a structure around this fire first."); return; }

            GetStructureFootprint(seeds, out var visited);
            var positions = visited.Select(w => ProjectToTerrain(w.transform.position)).ToList();
            var zdoIds = visited
                .Select(w => w.GetComponent<ZNetView>())
                .Where(zv => zv != null && zv.IsValid())
                .Select(zv => zv.GetZDO().m_uid)
                .ToList();
            string pieceStr = string.Join("|", zdoIds.Select(id => $"{id.UserID}:{id.ID}"));
            player.m_customData[RockStandPiecesKey] = pieceStr;
            string posStr = string.Join("|", positions.Select(p => $"{p.x:F2},{p.y:F2},{p.z:F2}"));
            player.m_customData[RockStandKey] = posStr;
            player.Message(MessageHud.MessageType.Center, message);
        }

        static Dictionary<ZDOID, ZDO>? _zdoManObjects;
        static Dictionary<ZDOID, ZDO>? GetAllZDOs()
        {
            if (_zdoManObjects != null) return _zdoManObjects;
            var f = typeof(ZDOMan).GetField("m_objectsByID",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            _zdoManObjects = f?.GetValue(ZDOMan.instance) as Dictionary<ZDOID, ZDO>;
            return _zdoManObjects;
        }

        internal static Vector3 FindNewestTombstonePos(long playerID)
        {
            var all = GetAllZDOs();
            if (all == null) return Vector3.zero;

            int tombHash = "Player_tombstone".GetStableHashCode();
            ZDO? newest = null;
            long newestTime = 0;
            foreach (var zdo in all.Values)
            {
                if (zdo.GetPrefab() != tombHash) continue;
                if (zdo.GetLong(ZDOVars.s_owner, 0L) != playerID) continue;
                long t = zdo.GetLong(ZDOVars.s_timeOfDeath, 0L);
                if (t > newestTime) { newestTime = t; newest = zdo; }
            }
            return newest?.GetPosition() ?? Vector3.zero;
        }

        internal static void CompleteCorpseSeek(Player player, Vector3 pos, string message)
        {
            if (pos == Vector3.zero)
            {
                player.Message(MessageHud.MessageType.Center, "No grave found in this world.");
                return;
            }
            player.Message(MessageHud.MessageType.Center, message);
            player.TeleportTo(pos + Vector3.up, player.transform.rotation, distantTeleport: true);
            ((MonoBehaviour)plugin).StartCoroutine(CorpseGraceRoutine(player));
        }

        private static System.Collections.IEnumerator CorpseGraceRoutine(Player player)
        {
            float duration = 30f;
            player.m_aiSkipTarget = true;
            player.Message(MessageHud.MessageType.TopLeft, $"Grace: {(int)duration}s");
            while (duration > 0f)
            {
                yield return new WaitForSeconds(1f);
                duration -= 1f;
                if (player == null) yield break;
                if ((int)duration % 10 == 0 && duration > 0f)
                    player.Message(MessageHud.MessageType.TopLeft, $"Grace: {(int)duration}s");
            }
            if (player != null) player.m_aiSkipTarget = false;
        }

        // ── Legendary weapon rituals ─────────────────────────────────────────

        internal static void ActivateLegendaryWeapon(LegendaryDef def, Player player, string message, float mult = 1f)
        {
            if (FlamingSwordExpiry > 0f) DeactivateLegendaryWeapon(player, immediate: true);

            var rf2 = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var currentRight = typeof(Humanoid).GetField("m_rightItem", rf2)?.GetValue(player) as ItemDrop.ItemData;

            if (currentRight?.m_shared?.m_skillType != def.SkillType)
            {
                player.Message(MessageHud.MessageType.Center, $"You must hold a {def.SkillLabel} to answer the call.");
                return;
            }

            if (currentRight != null)
            {
                player.UnequipItem(currentRight);
                player.GetInventory().RemoveItem(currentRight);
            }

            var newItem = player.GetInventory().AddItem(def.Prefab, 1, 1, 0, 0L, "", false);
            if (newItem == null)
            {
                player.Message(MessageHud.MessageType.Center, "No room in your pack.");
                if (currentRight != null) { player.GetInventory().AddItem(currentRight); player.EquipItem(currentRight); }
                return;
            }

            _activeLegendaryDef     = def;
            _legendaryOrigItem      = currentRight;
            _legendaryActiveItem    = newItem;
            _legendaryActivePrefab  = def.Prefab;
            player.EquipItem(newItem);
            SpawnSmokePuff(player);

            float duration = (Cfg.Rituals.Items.GetValueOrDefault(def.Key)?.Duration ?? 60f) * mult;
            FlamingSwordExpiry = Time.time + duration;

            // Persist so we can clean up if the player logs out mid-ritual
            long expiryEpoch = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)duration;
            player.m_customData["ath_legendary_key"]        = def.Key;
            player.m_customData["ath_legendary_expiry"]     = expiryEpoch.ToString();
            player.m_customData["ath_legendary_orig"]       = currentRight?.m_dropPrefab?.name ?? "";
            player.m_customData["ath_legendary_orig_level"] = (currentRight?.m_quality ?? 1).ToString();

            var se = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "SE_LegendaryWeapon") ?? LegendarySE;
            if (se != null) { se.m_ttl = duration; player.GetSEMan().AddStatusEffect(se, true); }

            TryPlayEmote(player, "cheer");

            Transform? handPt = player.transform.Find("Visual/Armature/Hips/Spine/Spine1/Spine2/RightShoulder/RightArm/RightForeArm/RightHand/RightHandMiddle1")
                             ?? player.transform;
            Vector3 strike = handPt.position + Vector3.up * 0.5f + player.transform.forward * 0.5f;
            Scheduler?.RunDelayed(0.5f, () => BroadcastVfx(strike, "fx_chainlightning_hit", 4f));

            player.Message(MessageHud.MessageType.Center, message);
            Log.LogInfo($"[Pilgrim] Legendary: swapped in {def.Prefab} for {duration}s");
        }

        static void TryPlayEmote(Player player, string emoteName)
        {
            try
            {
                if (player != Player.m_localPlayer) return;
                player.StartEmote(emoteName, true);
            }
            catch (System.Exception ex)
            {
                Log.LogWarning($"[Pilgrim] TryPlayEmote failed: {ex.Message}");
            }
        }

        internal static void DeactivateLegendaryWeapon(Player player, bool immediate = false)
        {
            FlamingSwordExpiry = 0f;
            player.m_customData.Remove("ath_legendary_key");
            player.m_customData.Remove("ath_legendary_expiry");
            player.m_customData.Remove("ath_legendary_orig");
            player.m_customData.Remove("ath_legendary_orig_level");
            BroadcastVfx(player.transform.position, "fx_fireskeleton_nova", 0f);
            if (immediate) FinishLegendarySwapBack(player);
            else Scheduler?.RunDelayed(0.5f, () => FinishLegendarySwapBack(player));
        }

        static void FinishLegendarySwapBack(Player player)
        {
            if (_legendaryActivePrefab != null)
            {
                var inv = player.GetInventory();
                // Always re-resolve by prefab name — stored reference goes stale after in-inventory moves
                var current = inv.GetAllItems()
                    .FirstOrDefault(i => i.m_dropPrefab?.name == _legendaryActivePrefab);
                if (current != null)
                {
                    player.UnequipItem(current);
                    inv.RemoveItem(current);
                }
                if (_legendaryOrigItem != null)
                {
                    inv.AddItem(_legendaryOrigItem);
                    player.EquipItem(_legendaryOrigItem);
                }
                _legendaryActiveItem   = null;
                _legendaryActivePrefab = null;
                _legendaryOrigItem     = null;
            }
            SpawnSmokePuff(player);
            player.GetSEMan().RemoveStatusEffect(LegendarySE?.NameHash() ?? 0);
            string deactivateMsg = Cfg.Rituals.Items.GetValueOrDefault(_activeLegendaryDef.Key)?.Message
                                   ?? _activeLegendaryDef.DefaultDeactivateMsg;
            player.Message(MessageHud.MessageType.TopLeft, deactivateMsg);
        }

        internal static bool HasAnyActiveRitual(Player player)
        {
            if (GiantExpiry        > 0f) return true;
            if (BurdenExpiry       > 0f) return true;
            if (FlamingSwordExpiry > 0f) return true;
            if (FeatherRitualExpiry > 0f) return true;
            if (WaterWalkExpiry    > 0f) return true;
            if (ClearSkiesExpiry   > 0f) return true;
            if (RainExpiry         > 0f) return true;
            if (SeekEnvExpiry      > 0f) return true;
            if (DungeonEnvExpiry   > 0f) return true;
            if (HomeEnvExpiry      > 0f) return true;
            if (ShieldBubbleExpiry > 0f && Time.time < ShieldBubbleExpiry) return true;
            if (ActiveCampfireWard != null) return true;
            if (ActiveStructureRitual != null) return true;
            // Guiding wind SE may outlive SeekEnvExpiry
            if (player.GetSEMan().HaveStatusEffect(GuidingWindSE?.NameHash() ?? 0)) return true;
            return false;
        }

        internal static void RelinquishAll(Player player)
        {
            if (!HasAnyActiveRitual(player)) return;

            // Rituals with dedicated deactivation paths
            if (GiantExpiry > 0f)        DeactivateGiant(player);
            if (BurdenExpiry > 0f)       DeactivateBurden(player);
            if (FlamingSwordExpiry > 0f) DeactivateLegendaryWeapon(player, immediate: true);

            if (ShieldBubbleExpiry > 0f)
            {
                ShieldBubbleExpiry = 0f;
                var hash = ShieldBubbleSE?.NameHash() ?? 0;
                if (hash != 0) player.GetSEMan().RemoveStatusEffect(hash);
                // Belt-and-suspenders: also remove any SE_Shield in SEMan
                var active = player.GetSEMan().GetStatusEffects()?.Find(s => s is SE_Shield);
                if (active != null) player.GetSEMan().RemoveStatusEffect(active.NameHash());
            }
            if (ActiveCampfireWard != null)
            {
                Object.Destroy(ActiveCampfireWard);
                ActiveCampfireWard = null;
                CampfireWardExpiry = 0f;
                foreach (var peer in ZNet.instance?.GetPeers() ?? new System.Collections.Generic.List<ZNetPeer>())
                    ZRoutedRpc.instance.InvokeRoutedRPC(peer.m_uid, CampfireWardCancelRPC);
            }

            // Feather: remove SE explicitly (expiry only gates our damage patch)
            if (FeatherRitualExpiry > 0f)
            {
                FeatherRitualExpiry = 0f;
                player.GetSEMan().RemoveStatusEffect("SE_PilgrimFeather".GetStableHashCode());
                if (FeatherJumpActive)
                {
                    player.m_jumpForce /= FeatherJumpMult;
                    FeatherJumpActive = false;
                }
            }

            // WaterWalk: remove SE and broadcast wind reset
            if (WaterWalkExpiry > 0f)
            {
                WaterWalkExpiry = 0f;
                player.GetSEMan().RemoveStatusEffect(WaterWalkSE?.NameHash() ?? 0);
                BroadcastWind(0f, -1f);
            }

            // Guiding wind SE + LastLight env
            bool hadSeek = SeekEnvExpiry > 0f ||
                           player.GetSEMan().HaveStatusEffect(GuidingWindSE?.NameHash() ?? 0);
            if (hadSeek)
            {
                SeekEnvExpiry = 0f;
                BossSeekTarget = null;
                player.GetSEMan().RemoveStatusEffect(GuidingWindSE?.NameHash() ?? 0);
            }

            if (ActiveStructureRitual != null)
            {
                Plugin.plugin.StopCoroutine(ActiveStructureRitual);
                ActiveStructureRitualCleanup?.Invoke();
                ActiveStructureRitual = null;
                ActiveStructureRitualCleanup = null;
            }

            // Remaining env-based: zero expiries and broadcast clear to all clients.
            bool hadEnv = hadSeek || ClearSkiesExpiry > 0f || RainExpiry > 0f ||
                          DungeonEnvExpiry > 0f || HomeEnvExpiry > 0f;
            ClearSkiesExpiry = 0f;
            RainExpiry       = 0f;
            DungeonEnvExpiry = 0f;
            HomeEnvExpiry    = 0f;
            if (hadEnv) BroadcastEnv("", "");

            player.Message(MessageHud.MessageType.Center, "The ritual ends.");
        }

        static void SpawnSmokePuff(Player player)
        {
            Transform? handPt = player.transform.Find("Visual/Armature/Hips/Spine/Spine1/Spine2/RightShoulder/RightArm/RightForeArm/RightHand/RightHandMiddle1")
                             ?? player.transform;
            BroadcastVfx(handPt.position, "vfx_Smoked", 3f);
        }

        // ── Trophy shrine logic ─────────────────────────────────────────────

        internal static void GrantTrophyPower(Player player, string trophyPrefab, Terminal? ctx = null, UnityEngine.Vector3? vfxPos = null)
        {
            if (!TrophyToPower.TryGetValue(trophyPrefab, out string power)) return;

            player.SetGuardianPower(power);

            string bossName = trophyPrefab.Replace("Trophy", "").Replace("TheElder", "The Elder")
                                          .Replace("DragonQueen", "Moder").Replace("GoblinKing", "Yagluth")
                                          .Replace("SeekerQueen", "The Queen");

            // Play VFX at the stand position — search ZNetScene for boss/power effects
            UnityEngine.Vector3 pos = vfxPos ?? player.transform.position;
            SpawnTrophyVFX(pos);

            player.Message(MessageHud.MessageType.TopLeft, "You claim the power of the forsaken.");
        }

        // ── Boss chain ──────────────────────────────────────────────────────

        internal static void SpawnRitualVFX(Vector3 firePos, Vector3 playerPos)
        {
            var awayDir = firePos - playerPos;
            awayDir.y = 0f;
            if (awayDir == Vector3.zero) awayDir = Vector3.forward;
            BroadcastVfx(firePos, "fx_batteringram_fire", 4f, Quaternion.LookRotation(awayDir.normalized));
            BroadcastVfx(firePos, "fx_fireskeleton_nova", 0f);
        }

        static void SpawnTrophyVFX(UnityEngine.Vector3 pos)
        {
            string[] candidates = { Plugin.Cfg.Trophies.Vfx, "vfx_guardianpower_activate", "vfx_offering", "vfx_lootspawn" };
            foreach (var name in candidates)
            {
                if (ZNetScene.instance?.GetPrefab(name) != null)
                {
                    BroadcastVfx(pos, name, 0f);
                    Plugin.Log.LogInfo($"[Pilgrim] Trophy VFX: {name}");
                    return;
                }
            }
        }

        static readonly (string boss, string prefab)[] BossChain =
        {
            ("Eikthyr",    "Eikthyrnir"),
            ("The Elder",  "GDKing"),
            ("Bonemass",   "Bonemass"),
            ("Moder",      "Dragonqueen"),
            ("Yagluth",    "GoblinKing"),
            ("The Queen",  "Mistlands_DvergrBossEntrance1"),
            ("Fader",      "FaderLocation"),
            // TODO: DeepNorth boss — prefab name unknown, add when content ships
        };

        static readonly string[] BossKeys =
        {
            "defeated_eikthyr",
            "defeated_gdking",
            "defeated_bonemass",
            "defeated_dragon",
            "defeated_goblinking",
            "defeated_queen",
            "defeated_fader",
        };

        // Per-player progression: check if player personally collected the boss trophy
        static readonly string[] BossTrophies =
        {
            "TrophyEikthyr",
            "TrophyTheElder",
            "TrophyBonemass",
            "TrophyDragonQueen",
            "TrophyGoblinKing",
            "TrophySeekerQueen",
            "TrophyFader",
        };

        internal static (string? boss, string? prefab) GetNextBoss(Player? player = null)
        {
            var zs = ZoneSystem.instance;
            if (zs == null) return (null, null);
            for (int i = 0; i < BossChain.Length; i++)
            {
                bool defeated = player != null && i < BossTrophies.Length
                    ? player.GetTrophies().Contains(BossTrophies[i])
                    : i < BossKeys.Length && zs.GetGlobalKey(BossKeys[i]);
                if (!defeated)
                    return (BossChain[i].boss, BossChain[i].prefab);
            }
            return (null, null);
        }

        internal static bool FindClosestLocation(string prefabName, Vector3 refPos, out Vector3 result)
        {
            result = Vector3.zero;
            var zs = ZoneSystem.instance;
            if (zs == null) return false;
            if (zs.FindClosestLocation(prefabName, refPos, out var loc))
            {
                result = loc.m_position;
                return true;
            }
            return false;
        }

        // ── Helpers ─────────────────────────────────────────────────────────

        static void PrintSchedule(Terminal.ConsoleEventArgs args, EnvScheduler s)
        {
            args.Context.AddString($"Scheduler : {(s.Active ? "ON" : "OFF")}  |  prob {s.Probability:P0}");
            args.Context.AddString($"Night pool: {string.Join(", ", s.NightPool)}");
            args.Context.AddString($"Noon pool : {string.Join(", ", s.NoonPool)}");
        }

        static string? GetEnvSetupName(EnvMan em, string fieldName)
        {
            var f = typeof(EnvMan).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (f?.GetValue(em) is EnvSetup es && !string.IsNullOrEmpty(es.m_name)) return es.m_name;
            return null;
        }

        static object? AnyField(object obj, params string[] names)
        {
            var type = obj.GetType();
            foreach (var name in names)
            {
                var f = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                var v = f?.GetValue(obj);
                if (v != null) return v;
            }
            return null;
        }

        static void Msg(Terminal? ctx, string text)
        {
            if (ctx != null) ctx.AddString(text);
            else MessageHud.instance?.ShowMessage(MessageHud.MessageType.TopLeft, text);
        }

        static void Announce(string text)
        {
            if (Chat.instance != null)
                Chat.instance.SendText(Talker.Type.Normal, text);
        }

        internal static float GetTod()
        {
            var em = EnvMan.instance;
            if (em != null)
            {
                var rf = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
                // Newer Valheim: m_debugTimeOfDay=bool, m_debugTime=float
                var enableField = typeof(EnvMan).GetField("m_debugTimeOfDay", rf);
                var timeField   = typeof(EnvMan).GetField("m_debugTime",      rf);
                if (enableField?.GetValue(em) is bool enabled && enabled && timeField?.GetValue(em) is float t)
                    return t;
            }
            if (ZNet.instance == null) return 0f;
            const float dayLen = 1800f;
            return (float)(ZNet.instance.GetTimeSeconds() % dayLen / dayLen);
        }

        static string GetTodLabel(float t)
        {
            if (t < 0.25f) return "night";
            if (t < 0.32f) return "dawn";
            if (t < 0.50f) return "morning";
            if (t < 0.68f) return "afternoon";
            if (t < 0.75f) return "dusk";
            return "night";
        }

        internal static System.Random GetRng() => Rng;
    }

    // ── Harmony: feather fall — zero fall damage while ritual active ─────────

    [HarmonyPatch(typeof(Character), "ApplyDamage")]
    class FeatherFallPatch
    {
        static void Prefix(Character __instance, ref HitData hit)
        {
            if (__instance != Player.m_localPlayer) return;
            if (Time.time > Plugin.FeatherRitualExpiry) return;
            // Zero out fall damage specifically
            if (hit.m_hitType == HitData.HitType.Fall)
                hit.m_damage.m_damage = 0f;
        }
    }

    // ── Harmony: water walk suppresses swimming ──────────────────────────────

    [HarmonyPatch(typeof(Character), "IsOnGround")]
    class WaterWalkGroundPatch
    {
        static bool Prefix(Character __instance, ref bool __result)
        {
            if (__instance != Player.m_localPlayer) return true;
            if (Plugin.WaterWalkExpiry <= 0f || Time.time >= Plugin.WaterWalkExpiry) return true;
            // Only treat as grounded when within 0.5m of water surface — prevents mid-air re-jumping
            WaterVolume? vol = null;
            float wl = Floating.GetWaterLevel(__instance.transform.position, ref vol);
            if (__instance.transform.position.y <= wl + 0.02f)
            { __result = true; return false; }
            return true;
        }
    }

    [HarmonyPatch(typeof(Character), "IsSwimming")]
    class WaterWalkSwimPatch
    {
        static bool Prefix(ref bool __result)
        {
            if (Plugin.WaterWalkExpiry > 0f && Time.time < Plugin.WaterWalkExpiry)
            { __result = false; return false; }
            return true;
        }
    }

    [HarmonyPatch(typeof(Character), "UpdateWater")]
    class WaterWalkUpdatePatch
    {
        static bool Prefix()
        {
            return !(Plugin.WaterWalkExpiry > 0f && Time.time < Plugin.WaterWalkExpiry);
        }
    }

    [HarmonyPatch(typeof(Character), "Jump")]
    class WaterWalkJumpPatch
    {
        static void Postfix(Character __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (Plugin.WaterWalkExpiry <= 0f || Time.time >= Plugin.WaterWalkExpiry) return;
            WaterVolume? vol = null;
            float wl = Floating.GetWaterLevel(__instance.transform.position, ref vol);
            if (__instance.transform.position.y > wl + 0.5f) return; // already airborne
            var rf = BindingFlags.Instance | BindingFlags.NonPublic;
            if (typeof(Character).GetField("m_body", rf)?.GetValue(__instance) is Rigidbody rb)
                rb.AddForce(Vector3.up * 4f, ForceMode.VelocityChange);
        }
    }

    // ── Harmony: campfire hover text shows available rituals ────────────────

    [HarmonyPatch(typeof(Fireplace), "GetHoverText")]
    class FireplaceHoverPatch
    {
        // Last completed async result per fireplace instance ID
        static readonly Dictionary<int, string> _structureTag  = new();
        // When we last kicked off a refresh per fireplace
        static readonly Dictionary<int, float>  _structureNext = new();

        static void Postfix(Fireplace __instance, ref string __result)
        {
            if (!__instance.IsBurning()) return;
            string goName = __instance.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            if (!System.Array.Exists(Plugin.CampfirePrefabs, p => goName.StartsWith(p))) return;

            if (!Plugin.Cfg.Rituals.Enabled) return;
            var player = Player.m_localPlayer;

            var items = Plugin.Cfg.Rituals.Items;
            // σ remap: discovery (known-ness) tracks the OFFERING key; the effect shown/grouped is
            // σ(offering). Identity when the feature is off, so hints read exactly as before.
            var sigma = Plugin.RitualPermutation();
            string Eff(string k) => sigma.TryGetValue(k, out var e) ? e : k;
            bool KnownAndEnabled(string key) =>
                items.TryGetValue(Eff(key), out var r) && r.Enabled &&
                (player == null || Plugin.IsRitualKnown(player, key));

            // Group known rituals by domain (order within domain = RitualItemMap order).
            // Tuple key = the EFFECT key so downstream (structure tag, duration) describes the effect.
            var domainMap = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<(string key, string label, string hoverText)>>();
            var domainOrder = new System.Collections.Generic.List<string>();
            var allKeys   = new System.Collections.Generic.HashSet<string>();
            var knownKeys = new System.Collections.Generic.HashSet<string>();

            var seenKeys = new HashSet<string>();
            foreach (var (_, _, key, display) in Plugin.RitualItemMap)
            {
                if (!seenKeys.Add(key)) continue;
                string effectKey = Eff(key);
                if (!items.TryGetValue(effectKey, out var rc) || !rc.Enabled) continue;
                allKeys.Add(key);
                if (player != null && Plugin.IsRitualKnown(player, key)) knownKeys.Add(key);
                if (!KnownAndEnabled(key)) continue;
                string domain = string.IsNullOrEmpty(rc.Domain) ? "Blessings" : rc.Domain;
                if (!domainMap.ContainsKey(domain)) { domainMap[domain] = new System.Collections.Generic.List<(string,string,string)>(); domainOrder.Add(domain); }
                domainMap[domain].Add((effectKey, display, rc.HoverText));
            }

            if (domainOrder.Count == 0) return;

            int pageCount = domainOrder.Count;
            Plugin.HintPage = Plugin.HintPage % pageCount;
            string currentDomain = domainOrder[Plugin.HintPage];
            var pageRituals = domainMap[currentDomain];

            // Known/total for this domain
            int domainKnown = 0, domainTotal = 0;
            var seenCount = new HashSet<string>();
            foreach (var (_, _, k, _) in Plugin.RitualItemMap)
            {
                if (!seenCount.Add(k)) continue;
                if (!items.TryGetValue(Eff(k), out var rc2) || !rc2.Enabled) continue;
                string d = string.IsNullOrEmpty(rc2.Domain) ? "Blessings" : rc2.Domain;
                if (d != currentDomain) continue;
                domainTotal++;
                if (player != null && Plugin.IsRitualKnown(player, k)) domainKnown++;
            }

            string cdStr    = Plugin.RitualCooldownRemaining > 0f ? $" <color=red>({Plugin.RitualCooldownRemaining:F0}s)</color>" : "";
            string countStr = $" <color={(knownKeys.Count < allKeys.Count ? "yellow" : "green")}>{knownKeys.Count}/{allKeys.Count}</color>";
            float pm = Plugin.PrimeMultiplier(__instance);
            string primeStr = Plugin.IsPrimed(__instance) ? $" <color=#00FFFF>[×{pm:F2}]</color>" : "";
            __result += $"\n<size=13><color=orange>── Offerings{countStr}{cdStr} ──</color>{primeStr}";
            if (Plugin.ShowHintsEnabled)
            {
                string domainDurTag = "";
                if (currentDomain == "Weapons")
                {
                    float mult = player != null ? Plugin.RitualMultiplier(__instance, player) : 1f;
                    foreach (var (k2, _, _) in pageRituals)
                    {
                        if (items.TryGetValue(k2, out var rcD) && rcD.Duration > 0f)
                        {
                            int secs = Mathf.RoundToInt(rcD.Duration * mult);
                            domainDurTag = $" <color=grey>(~{secs}s)</color>";
                            break;
                        }
                    }
                }
                string domainKnownStr = $" <color={(domainKnown < domainTotal ? "yellow" : "green")}>{domainKnown}/{domainTotal}</color>";
                __result += $"\n<color=orange>{currentDomain}{domainKnownStr}{domainDurTag}</color>";
                foreach (var (key, item, hoverText) in pageRituals)
                {
                    string structureTag = "";
                    if (Plugin.StructureRitualKeys.Contains(key))
                    {
                        int id = __instance.GetInstanceID();
                        float now = Time.time;
                        // Show last known result immediately (no stall)
                        _structureTag.TryGetValue(id, out structureTag);
                        // Kick off a background refresh if the cache is stale
                        if (!_structureNext.TryGetValue(id, out float nextTime) || now >= nextTime)
                        {
                            _structureNext[id] = now + 2f;
                            // Snapshot all Unity data on the main thread (fast)
                            var fpPos = __instance.transform.position;
                            var fpGo = __instance.gameObject;
                            var allWnt = Physics.OverlapSphere(fpPos, 60f)
                                .Select(c => c.GetComponentInParent<WearNTear>())
                                .Where(w => w != null && w.gameObject != fpGo)
                                .Distinct().ToList();
                            // Build graph: index → snap point positions, index → piece center
                            var centers   = allWnt.Select(w => w.transform.position).ToArray();
                            var snapLists = allWnt.Select(w => {
                                var snaps = new List<Transform>();
                                w.GetComponent<Piece>()?.GetSnapPoints(snaps);
                                return snaps.Select(s => s.position).ToArray();
                            }).ToArray();
                            // Seeds = pieces within 2m of fire
                            var seedIdxs = allWnt
                                .Select((w, i) => (w, i))
                                .Where(x => Vector3.Distance(x.w.transform.position, fpPos) <= 2f)
                                .Select(x => x.i).ToList();
                            System.Threading.Tasks.Task.Run(() =>
                            {
                                const float snapTol = 0.35f;
                                string tag;
                                if (seedIdxs.Count == 0)
                                {
                                    tag = "\n    <color=red>↳ build a structure around this fire</color>";
                                }
                                else
                                {
                                    // BFS purely on snapshot data — no Unity API calls
                                    var visited = new HashSet<int>();
                                    var queue   = new Queue<int>(seedIdxs);
                                    foreach (var i in seedIdxs) visited.Add(i);
                                    while (queue.Count > 0)
                                    {
                                        int cur = queue.Dequeue();
                                        foreach (var sp in snapLists[cur])
                                        {
                                            for (int nb = 0; nb < allWnt.Count; nb++)
                                            {
                                                if (visited.Contains(nb)) continue;
                                                bool snapped = false;
                                                foreach (var nbSp in snapLists[nb])
                                                    if (Vector3.Distance(nbSp, sp) <= snapTol) { snapped = true; break; }
                                                if (snapped) { visited.Add(nb); queue.Enqueue(nb); }
                                            }
                                        }
                                    }
                                    tag = $"\n    <color=green>↳ {visited.Count} pieces connected — will be consumed</color>";
                                }
                                // Write result — Dictionary write from bg thread is safe here because
                                // we only write once per refresh cycle and reads are benign races on a string ref
                                _structureTag[id] = tag;
                            });
                        }
                    }
                    __result += $"\n  <color=yellow>{item}</color> — {hoverText}{structureTag}";
                }
                string pageInfo = pageCount > 1 ? $" <color=grey>({Plugin.HintPage + 1}/{pageCount})</color>" : "";
                string rHint   = pageCount > 1 ? $"  <color=grey>[R] Next page</color>" : "";
                __result += $"\n<color=grey>[H] Hide</color>{rHint}{pageInfo}</size>";
            }
            else
            {
                __result += $"\n<color=grey>[H] Show</color></size>";
            }
        }
    }

    // ── Harmony: campfire ritual via hotbar number key ───────────────────────

    [HarmonyPatch(typeof(Player), "UseHotbarItem")]
    class UseHotbarItemPatch
    {

        static bool Prefix(Player __instance, int index)
        {
            if (__instance != Player.m_localPlayer) return true;

            // Check if looking at a burning campfire
            var hoverObj = __instance.GetHoverObject();
            if (hoverObj == null) return true;

            var fp = hoverObj.GetComponentInParent<Fireplace>();
            if (fp == null || !fp.IsBurning()) return true;

            string goName = fp.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            if (!System.Array.Exists(Plugin.CampfirePrefabs, p => goName.StartsWith(p))) return true;
            if (!Plugin.Cfg.Rituals.Enabled) return true;

            // Check hotbar slot (index is 1-based in Valheim)
            var item = __instance.GetInventory().GetItemAt(index - 1, 0);
            if (item == null) return true;

            string prefab = item.m_dropPrefab?.name ?? "";
            if (string.IsNullOrEmpty(prefab))
            {
                var match = ObjectDB.instance?.m_items?.Find(
                    go => go.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == item.m_shared?.m_name);
                prefab = match?.name ?? "";
            }
            if (string.IsNullOrEmpty(prefab)) return true;
            var ritualItems = Plugin.Cfg.Rituals.Items;

            // ── σ remap ──────────────────────────────────────────────────────────
            // Discovery (known-ness) tracks the OFFERING; the effect that fires is σ(offering).
            // The dispatch below keys off `prefab`, so for a KNOWN offering we swap `prefab` to the
            // canonical prefab of the remapped effect and let the existing branches run it. The real
            // offered item is kept in `offeredPrefab` for consumption. When σ is identity (generation 0
            // / remap off) we leave `prefab` untouched, so behavior is unchanged.
            string offeredPrefab = prefab;
            string? ingredientKey = Plugin.ResolveIngredientKey(offeredPrefab);
            if (ingredientKey != null && Plugin.IsRitualKnown(__instance, ingredientKey))
            {
                string effectKey = Plugin.RitualPermutation().TryGetValue(ingredientKey, out var ek) ? ek : ingredientKey;
                if (effectKey != ingredientKey)
                    prefab = Plugin.CanonicalIngredient(effectKey) ?? prefab;
            }

            // Known-ness is checked against the OFFERING (ingredientKey); `enabled` against the effect
            // (the branch's key). For non-ritual items ingredientKey is null → no branch fires.
            bool RitualEnabled(string key) =>
                ritualItems.TryGetValue(key, out var r) && r.Enabled &&
                ingredientKey != null && Plugin.IsRitualKnown(__instance, ingredientKey);
            string RitualMsg(string key, string fallback) =>
                ritualItems.TryGetValue(key, out var r) ? r.Message : fallback;

            bool isRitual = (prefab == Plugin.SeekFood       && RitualEnabled("seek_altar"))
                         || (prefab.StartsWith("Mushroom")  && RitualEnabled("restore_power"))
                         || (prefab == Plugin.HomeFood       && RitualEnabled("seek_bed"))
                         || (prefab == Plugin.WakeHomeFood   && RitualEnabled("wake_home"))
                         || (prefab == Plugin.FeatherFood    && RitualEnabled("feather_fall"))
                         || (prefab == Plugin.TraderFood     && RitualEnabled("seek_trader"))
                         || (prefab.StartsWith("Trophy")    && RitualEnabled("seek_dungeon"))
                         || (prefab == "GreydwarfEye"        && RitualEnabled("clear_skies"))
                         || (prefab == "Stone"               && RitualEnabled("water_walk"))
                         || (prefab == Plugin.GrowthFood     && RitualEnabled("growth"))
                         || (prefab == Plugin.PlayerSeekFood && RitualEnabled("seek_player"))
                         || (prefab == Plugin.KindleFood     && RitualEnabled("kindle"))
                         || (prefab == Plugin.TameFood       && RitualEnabled("tame_flock"))
                         || (prefab == Plugin.MeadFood       && RitualEnabled("mead_ripen"))
                         || (prefab == Plugin.GiantFood       && RitualEnabled("giant"))
                         || (prefab.StartsWith("Fish")        && RitualEnabled("bountiful"))
                         || (prefab == Plugin.BurdenFood      && RitualEnabled("burden"))
                         || (prefab == Plugin.WardFood         && RitualEnabled("ward_bubble"))
                         || (prefab == Plugin.CampfireWardFood && RitualEnabled("campfire_ward"))
                         || (prefab == Plugin.RepairFood       && RitualEnabled("repair"))
                         || (prefab == Plugin.TarMoatFood      && RitualEnabled("tar_moat"))
                         || (prefab == Plugin.FireWallFood     && RitualEnabled("fire_wall"))
                         || (prefab == Plugin.CorpseFood       && RitualEnabled("seek_corpse"))
                         || (prefab == Plugin.MistFood         && RitualEnabled("clear_mist"))
                         || (Plugin.TreeStandSeeds.ContainsKey(prefab) && RitualEnabled("tree_stand"))
                         || (prefab == "WitheredBone" && RitualEnabled("rock_stand"))
                         || (prefab == Plugin.PrimeFood && RitualEnabled("prime"))
                         || Plugin.HuntDefs.Any(d => prefab == Plugin.HuntIngredient(d) && RitualEnabled(d.Key))
                         || (Plugin.LegendaryIngredientMatch(prefab) is string lk && RitualEnabled(lk));
            if (!isRitual) return true;

            // Global cooldown check
            if (Plugin.RitualCooldownRemaining > 0f)
            {
                __instance.Message(MessageHud.MessageType.Center,
                    "The fire is not ready...");
                return false;
            }

            Plugin.SpawnRitualVFX(fp.transform.position, __instance.transform.position);
            float primeMult  = Plugin.PrimeMultiplier(fp);
            float ritualMult = Plugin.RitualMultiplier(fp, __instance) * primeMult;
            void ClearPrime() { var zdo2 = fp.GetComponent<ZNetView>()?.GetZDO(); if (zdo2 != null) zdo2.Set(Plugin.PrimeDayKey, ""); }
            void Consume(string ritualKey = "", bool clearPrime = true) { CartUpgrade.RemoveByPrefab(__instance.GetInventory(), offeredPrefab, 1); Plugin.RitualCooldownRemaining = Plugin.RitualCooldownDuration; if (!string.IsNullOrEmpty(ritualKey)) Plugin.RecordRitualUse(__instance, ritualKey); if (clearPrime) ClearPrime(); }

            if (prefab == Plugin.SeekFood)
            {
                if (__instance.GetSEMan().HaveStatusEffect(Plugin.GuidingWindSE?.NameHash() ?? 0))
                { __instance.Message(MessageHud.MessageType.Center, "The wind already guides you."); return false; }
                Consume("seek_altar"); Plugin.ActivateSeek(message: RitualMsg("seek_altar", "The wind stirs."), mult: ritualMult, ingredient: prefab); return false;
            }
            if (prefab.StartsWith("Mushroom"))
            {
                var rf0 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var cdField = typeof(Player).GetField("m_guardianPowerCooldown", rf0);
                float cd0 = cdField?.GetValue(__instance) is float v ? v : 0f;
                if (cd0 <= 0f) { __instance.Message(MessageHud.MessageType.Center, "Your power is already ready."); return false; }
                Consume("restore_power"); Plugin.ActivateCooldownReset(__instance, RitualMsg("restore_power", "The storm answers."), ritualMult); return false;
            }
            if (prefab == Plugin.HomeFood)
            {
                Consume("seek_bed"); Plugin.ActivateHomeSeek(__instance, RitualMsg("seek_bed", "The flower carries you home...")); return false;
            }
            if (prefab == Plugin.WakeHomeFood)
            {
                var profile = Game.instance?.GetPlayerProfile();
                if (profile == null || !profile.HaveCustomSpawnPoint())
                { __instance.Message(MessageHud.MessageType.Center, "You have no bed to wake in."); return false; }
                if (Plugin.IsHomesick(__instance))
                { __instance.Message(MessageHud.MessageType.Center, "You already long for home."); return false; }
                Consume("wake_home"); Plugin.ActivateHomesick(__instance, RitualMsg("wake_home", "You long for home")); return false;
            }
            if (prefab == Plugin.FeatherFood)
            {
                Consume("feather_fall"); Plugin.ActivateFeatherRitual(__instance, RitualMsg("feather_fall", "The feathers catch the wind."), ritualMult, jumpBoost: primeMult > 1f); return false;
            }
            if (prefab == Plugin.TraderFood)
            {
                Consume("seek_trader"); Plugin.ActivateTraderSeek(__instance); return false;
            }
            if (prefab.StartsWith("Trophy"))
            {
                Consume("seek_dungeon"); Plugin.ActivateDungeonSeek(__instance, prefab, RitualMsg("seek_dungeon", "The veil parts — something stirs nearby.")); return false;
            }
            if (prefab == "GreydwarfEye")
            {
                Consume("clear_skies"); Plugin.ActivateClearSkies(__instance, RitualMsg("clear_skies", "The clouds part."), ritualMult); return false;
            }
            if (prefab == "Stone")
            {
                Consume("water_walk"); Plugin.ActivateWaterWalk(__instance, RitualMsg("water_walk", "The sea grows still beneath your feet."), ritualMult); return false;
            }
            if (prefab == Plugin.GrowthFood)
            {
                if (Plugin.GrowthBlessingActive)
                { __instance.Message(MessageHud.MessageType.Center, "The seed's blessing already waits in your dreams."); return false; }
                Consume("growth"); Plugin.GrowthBlessingActive = true;
                __instance.Message(MessageHud.MessageType.Center, RitualMsg("growth", "The seed remembers the earth. Sleep, and your crops will answer."));
                return false;
            }
            if (prefab == Plugin.PlayerSeekFood)
            {
                Consume("seek_player"); Plugin.ActivatePlayerSeek(__instance); return false;
            }
            if (prefab == Plugin.KindleFood)
            {
                Consume("kindle"); Plugin.ActivateKindle(__instance, RitualMsg("kindle", "The darkness yields.")); return false;
            }
            if (prefab == Plugin.TameFood)
            {
                if (Plugin.TameBlessingActive)
                { __instance.Message(MessageHud.MessageType.Center, "The bond already waits in your dreams."); return false; }
                Consume("tame_flock"); Plugin.TameBlessingActive = true;
                __instance.Message(MessageHud.MessageType.Center, RitualMsg("tame_flock", "The bones remember loyalty. Sleep, and your flock will answer."));
                return false;
            }
            if (prefab == Plugin.MeadFood)
            {
                if (Plugin.MeadBlessingActive)
                { __instance.Message(MessageHud.MessageType.Center, "The mead already ripens in your dreams."); return false; }
                Consume("mead_ripen"); Plugin.MeadBlessingActive = true;
                __instance.Message(MessageHud.MessageType.Center, RitualMsg("mead_ripen", "The grain remembers the harvest. Sleep, and your mead will answer."));
                return false;
            }
            if (prefab == Plugin.GiantFood)
            {
                if (RitualEnabled("giant"))
                { Consume("giant"); Plugin.ActivateGiant(__instance, RitualMsg("giant", "The mountain answers. You are vast."), ritualMult); return false; }
            }
            if (prefab.StartsWith("Fish") && RitualEnabled("bountiful"))
            {
                Consume("bountiful"); Plugin.ActivateBountiful(__instance, RitualMsg("bountiful", "The gods bless your bounty."), ritualMult); return false;
            }
            if (prefab == Plugin.BurdenFood)
            {
                if (RitualEnabled("burden"))
                { Consume("burden"); Plugin.ActivateBurden(__instance, RitualMsg("burden", "The weight is yours to bear."), ritualMult); return false; }
            }
            if (prefab == Plugin.WardFood)
            {
                Consume("ward_bubble"); Plugin.ActivateWard(__instance, fp, RitualMsg("ward_bubble", "A ward rises. None shall pass.")); return false;
            }
            if (prefab == Plugin.CampfireWardFood && RitualEnabled("campfire_ward"))
            {
                float wardDur = (Plugin.Cfg.Rituals.Items.GetValueOrDefault("campfire_ward")?.Duration ?? 60f) * ritualMult;
                Consume("campfire_ward"); Plugin.ActivateCampfireWard(__instance, fp, RitualMsg("campfire_ward", "A sanctuary rises. None shall enter."), wardDur); return false;
            }
            if (prefab == Plugin.RepairFood && RitualEnabled("repair"))
            {
                Consume("repair"); Plugin.ActivateRepair(__instance, fp, RitualMsg("repair", "The fire remembers. Your works are mended.")); return false;
            }
            if (prefab == Plugin.TarMoatFood && RitualEnabled("tar_moat"))
            {
                Consume("tar_moat"); Plugin.ActivateTarMoat(__instance, fp, RitualMsg("tar_moat", "The earth bleeds black. None shall cross.")); return false;
            }
            if (prefab == Plugin.FireWallFood && RitualEnabled("fire_wall"))
            {
                Consume("fire_wall"); Plugin.ActivateFireWall(__instance, fp, RitualMsg("fire_wall", "The structure burns. None shall pass.")); return false;
            }
            if (prefab == Plugin.CorpseFood && RitualEnabled("seek_corpse"))
            {
                Consume("seek_corpse"); Plugin.ActivateCorpseSeek(__instance, RitualMsg("seek_corpse", "The bones remember. Return to what was lost.")); return false;
            }
            if (prefab == Plugin.MistFood && RitualEnabled("clear_mist"))
            {
                Consume("clear_mist"); Plugin.ActivateClearMist(__instance, fp, RitualMsg("clear_mist", "The wisp answers. Mist retreats."), ritualMult); return false;
            }
            if (Plugin.TreeStandSeeds.ContainsKey(prefab) && RitualEnabled("tree_stand"))
            {
                if (__instance.m_customData.ContainsKey(Plugin.TreeStandKey))
                { __instance.Message(MessageHud.MessageType.Center, "The forest already waits in your dreams."); return false; }
                Consume("tree_stand"); Plugin.ActivateTreeStand(__instance, fp, prefab, RitualMsg("tree_stand", "The seeds remember the earth. Sleep, and the forest will answer.")); return false;
            }
            if (prefab == "WitheredBone" && RitualEnabled("rock_stand"))
            {
                if (__instance.m_customData.ContainsKey(Plugin.RockStandKey))
                { __instance.Message(MessageHud.MessageType.Center, "A stand of stones already awaits your rest."); return false; }
                Consume("rock_stand"); Plugin.ActivateRockStand(__instance, fp, RitualMsg("rock_stand", "The bones remember stone. Sleep, and the earth will answer.")); return false;
            }
            if (prefab == Plugin.PrimeFood && RitualEnabled("prime"))
            {
                var primeZdo = fp.GetComponent<ZNetView>()?.GetZDO();
                var existingPrime = primeZdo?.GetString(Plugin.PrimeDayKey, "") ?? "";
                if (!string.IsNullOrEmpty(existingPrime))
                { __instance.Message(MessageHud.MessageType.Center, "The gods already listen."); return false; }
                Consume("prime", clearPrime: false);
                primeZdo?.Set(Plugin.PrimeDayKey, ((float)(ZNet.instance.GetTimeSeconds() / EnvMan.instance.m_dayLengthSec)).ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
                __instance.Message(MessageHud.MessageType.Center, RitualMsg("prime", "The offering is made. The gods will answer.")); return false;
            }
            var huntMatch = System.Array.Find(Plugin.HuntDefs, d => prefab == Plugin.HuntIngredient(d) && RitualEnabled(d.Key));
            if (huntMatch.Key != null)
            {
                if (Plugin.ActivateHunt(huntMatch, __instance, fp, RitualMsg(huntMatch.Key, huntMatch.DefaultMessage))) Consume(huntMatch.Key);
                return false;
            }
            if (Plugin.LegendaryIngredientMatch(prefab) is string legendaryKey && RitualEnabled(legendaryKey))
            {
                var def = System.Array.Find(Plugin.LegendaryDefs, d => d.Key == legendaryKey);
                var rf3 = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var held = typeof(Humanoid).GetField("m_rightItem", rf3)?.GetValue(__instance) as ItemDrop.ItemData;
                if (held?.m_shared?.m_skillType != def.SkillType)
                { __instance.Message(MessageHud.MessageType.Center, $"You must hold a {def.SkillLabel} to answer the call."); return false; }
                Consume(legendaryKey); Plugin.ActivateLegendaryWeapon(def, __instance, RitualMsg(legendaryKey, def.DefaultActivateMsg), ritualMult); return false;
            }

            // Catch-all: suppress vanilla for any ritual item so we never see game rejection messages.
            // Match the real OFFERING (not the σ-remapped prefab) and gate the warning on the offering's
            // discovery, so an undiscovered offering just shows the hint.
            foreach (var (match, isPrefix, key, _) in Plugin.RitualItemMap)
            {
                bool matches = isPrefix ? offeredPrefab.StartsWith(match) : offeredPrefab == match;
                if (!matches) continue;
                // Known but config missing "giant" entry — execute if we can, else hint
                if (ritualItems.TryGetValue(key, out var r) && r.Enabled && Plugin.IsRitualKnown(__instance, key))
                    Plugin.Log.LogWarning($"[Pilgrim] Ritual '{key}' matched but not handled above — check UseHotbarItemPatch");
                else
                    __instance.Message(MessageHud.MessageType.Center, "You sense a ritual here, but don't yet understand this offering.");
                return false;
            }

            return true;
        }
    }

    // ── Harmony: ItemStand trophy shrine ────────────────────────────────────

    [HarmonyPatch(typeof(Player), "SetSleeping")]
    class GrowthBlessingPatch
    {
        static void Postfix(Player __instance, bool sleep)
        {
            if (!sleep || __instance != Player.m_localPlayer) return;

            const float radius = 50f;
            var pos = __instance.transform.position;

            if (Plugin.GrowthBlessingActive)
            {
                Plugin.GrowthBlessingActive = false;
                int count = 0;
                foreach (var plant in UnityEngine.Object.FindObjectsOfType<Plant>())
                {
                    if (Vector3.Distance(plant.transform.position, pos) > radius) continue;
                    var nview = plant.GetComponent<ZNetView>();
                    if (nview == null || !nview.IsValid()) continue;
                    // Claim ownership first — in co-op, crops planted by other players aren't
                    // owned by the sleeper, and Grow() (ZDO write + prefab swap) requires ownership.
                    nview.ClaimOwnership();
                    long ancientTicks = (ZNet.instance.GetTime() - System.TimeSpan.FromSeconds(10000)).Ticks;
                    nview.GetZDO().Set(ZDOVars.s_plantTime, ancientTicks);
                    plant.Grow();
                    count++;
                }
                if (count > 0)
                    __instance.Message(MessageHud.MessageType.TopLeft, $"{count} crops answered the blessing.");
            }

            if (Plugin.TameBlessingActive)
            {
                Plugin.TameBlessingActive = false;
                int tameCount = 0;
                foreach (var tameable in UnityEngine.Object.FindObjectsOfType<Tameable>())
                {
                    if (Vector3.Distance(tameable.transform.position, pos) > radius) continue;
                    var nview2 = tameable.GetComponent<ZNetView>();
                    if (nview2 == null || !nview2.IsValid()) continue;
                    // Read (replicated to all clients) before claiming: only affect in-progress taming.
                    float tame = nview2.GetZDO().GetFloat(ZDOVars.s_tameTimeLeft, -1f);
                    if (tame < 0f) continue;
                    // Claim ownership first — creatures tamed by other players aren't owned by the
                    // sleeper, and SetTamed writes to the ZDO which requires ownership.
                    nview2.ClaimOwnership();
                    var ch = tameable.GetComponent<Character>();
                    if (ch != null) ch.SetTamed(true);
                    tameCount++;
                }
                if (tameCount > 0)
                    __instance.Message(MessageHud.MessageType.TopLeft, $"{tameCount} creatures answered the bond.");
            }

            if (Plugin.MeadBlessingActive)
            {
            Plugin.MeadBlessingActive = false;
            int meadCount = 0;
            foreach (var fermenter in UnityEngine.Object.FindObjectsOfType<Fermenter>())
            {
                if (Vector3.Distance(fermenter.transform.position, pos) > radius) continue;
                var nview3 = fermenter.GetComponent<ZNetView>();
                if (nview3 == null || !nview3.IsValid()) continue;
                string content = nview3.GetZDO().GetString(ZDOVars.s_content);
                if (string.IsNullOrEmpty(content)) continue;
                long startTicks = nview3.GetZDO().GetLong(ZDOVars.s_startTime, 0L);
                if (startTicks == 0L) continue;
                var startDt = new System.DateTime(startTicks);
                double elapsed = (ZNet.instance.GetTime() - startDt).TotalSeconds;
                if (elapsed >= fermenter.m_fermentationDuration) continue;
                nview3.ClaimOwnership();
                long doneTicks = (ZNet.instance.GetTime() - System.TimeSpan.FromSeconds(fermenter.m_fermentationDuration)).Ticks;
                nview3.GetZDO().Set(ZDOVars.s_startTime, doneTicks);
                meadCount++;
            }
            if (meadCount > 0)
                __instance.Message(MessageHud.MessageType.TopLeft, $"{meadCount} fermenters answered the blessing.");
            }
        }
    }

    [HarmonyPatch(typeof(Player), "SetSleeping")]
    class TreeStandWakePatch
    {
        static void Postfix(Player __instance, bool sleep)
        {
            if (__instance != Player.m_localPlayer) return;

            // On sleep: destroy the structure pieces now that the screen has faded
            if (sleep)
            {
                if (!__instance.m_customData.TryGetValue(Plugin.TreeStandPiecesKey, out var pieceData)) return;
                __instance.m_customData.Remove(Plugin.TreeStandPiecesKey);
                foreach (var entry in pieceData.Split('|'))
                {
                    var tokens = entry.Split(':');
                    if (tokens.Length != 2) continue;
                    if (!long.TryParse(tokens[0], out long uid) || !uint.TryParse(tokens[1], out uint id)) continue;
                    var zdoid = new ZDOID(uid, id);
                    var go = ZNetScene.instance?.FindInstance(zdoid);
                    if (go != null) ZNetScene.instance.Destroy(go);
                }
                return;
            }

            // On wake (sleep=false): spawn the trees
            if (!__instance.m_customData.TryGetValue(Plugin.TreeStandKey, out var encoded)) return;
            __instance.m_customData.Remove(Plugin.TreeStandKey);

            var scene = ZNetScene.instance;
            if (scene == null) return;

            // Format: "seedPrefab;x,y,z|x,y,z|..."
            var parts    = encoded.Split(';');
            string seed  = parts.Length > 0 ? parts[0] : "FirCone";
            string posData = parts.Length > 1 ? parts[1] : encoded;
            if (!Plugin.TreeStandSeeds.TryGetValue(seed, out string treeName))
                treeName = "FirTree";
            var treePrefab = scene.GetPrefab(treeName);
            if (treePrefab == null) { Plugin.Log.LogWarning($"[Pilgrim] Tree prefab '{treeName}' not found"); return; }

            var positions = posData.Split('|')
                .Select(s => s.Split(','))
                .Where(p => p.Length == 3)
                .Select(p => new Vector3(float.Parse(p[0]), float.Parse(p[1]), float.Parse(p[2])))
                .ToList();

            int count = 0;
            foreach (var pos in positions)
            {
                var spawnPos = Plugin.ProjectToTerrain(pos);
                var rot      = UnityEngine.Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f);
                float scale  = UnityEngine.Random.Range(0.95f, 1.05f);
                // Instantiate via ZNetScene so the tree is networked and persists
                var go = Object.Instantiate(treePrefab, spawnPos, rot);
                var nview = go.GetComponent<ZNetView>();
                if (nview != null && nview.IsValid())
                    nview.GetZDO().Set(ZDOVars.s_scaleHash, scale);
                go.transform.localScale = Vector3.one * scale;
                count++;
            }
            string treeFriendly = seed switch
            {
                "FirCone"    => "fir trees",
                "PineCone"   => "pine trees",
                "Acorn"      => "oaks",
                "BeechSeeds" => "beech trees",
                "BirchSeeds" => "birch trees",
                _            => "trees",
            };
            if (count > 0)
                __instance.Message(MessageHud.MessageType.TopLeft, $"A stand of {count} {treeFriendly} has taken root.");
            Plugin.Log.LogInfo($"[Pilgrim] Tree stand: spawned {count} {treeName}");
        }
    }

    [HarmonyPatch(typeof(Player), "SetSleeping")]
    class RockStandWakePatch
    {
        static readonly string[] RockPrefabs = { "RockDolmen_1", "RockDolmen_2", "RockDolmen_3", "Rock_3", "Rock_4", "Rock_7" };

        static void Postfix(Player __instance, bool sleep)
        {
            if (__instance != Player.m_localPlayer) return;

            if (sleep)
            {
                if (!__instance.m_customData.TryGetValue(Plugin.RockStandPiecesKey, out var pieceData)) return;
                __instance.m_customData.Remove(Plugin.RockStandPiecesKey);
                foreach (var entry in pieceData.Split('|'))
                {
                    var tokens = entry.Split(':');
                    if (tokens.Length != 2) continue;
                    if (!long.TryParse(tokens[0], out long uid) || !uint.TryParse(tokens[1], out uint id)) continue;
                    var go = ZNetScene.instance?.FindInstance(new ZDOID(uid, id));
                    if (go != null) ZNetScene.instance.Destroy(go);
                }
                return;
            }

            if (!__instance.m_customData.TryGetValue(Plugin.RockStandKey, out var encoded)) return;
            __instance.m_customData.Remove(Plugin.RockStandKey);

            var scene = ZNetScene.instance;
            if (scene == null) return;

            var positions = encoded.Split('|')
                .Select(s => s.Split(','))
                .Where(p => p.Length == 3)
                .Select(p => new Vector3(float.Parse(p[0]), float.Parse(p[1]), float.Parse(p[2])))
                .ToList();

            Plugin.Log.LogInfo($"[Pilgrim] Rock stand wake: {positions.Count} positions encoded");
            int count = 0;
            foreach (var pos in positions)
            {
                string prefabName = RockPrefabs[UnityEngine.Random.Range(0, RockPrefabs.Length)];
                var rockPrefab = scene.GetPrefab(prefabName);
                Plugin.Log.LogInfo($"[Pilgrim] Rock stand: GetPrefab({prefabName}) = {(rockPrefab == null ? "NULL" : "found")}");
                if (rockPrefab == null) continue;
                var spawnPos = Plugin.ProjectToTerrain(pos);
                var rot = UnityEngine.Quaternion.Euler(
                    UnityEngine.Random.Range(-15f, 15f),
                    UnityEngine.Random.Range(0f, 360f),
                    UnityEngine.Random.Range(-15f, 15f));
                float scaleMult = UnityEngine.Random.Range(2.5f, 3.5f);
                var go = Object.Instantiate(rockPrefab, spawnPos, rot);
                go.transform.localScale *= scaleMult;
                spawnPos.y -= go.transform.localScale.y * 0.2f;
                go.transform.position = spawnPos;
                var nview = go.GetComponent<ZNetView>();
                if (nview != null && nview.IsValid())
                    nview.GetZDO().Set(ZDOVars.s_scaleHash, go.transform.localScale.x);
                count++;
            }
            if (count > 0)
                __instance.Message(MessageHud.MessageType.TopLeft, $"A stand of {count} stones has risen.");
            Plugin.Log.LogInfo($"[Pilgrim] Rock stand: spawned {count} rocks");
        }
    }

    [HarmonyPatch(typeof(ItemStand), "Interact")]
    class ItemStandPatch
    {
        static bool Prefix(ItemStand __instance, Humanoid user, bool hold, bool alt)
        {
            if (!Plugin.Cfg.Trophies.Enabled) return true;
            if (hold) return true;
            // The `alt` param is unreliable under ZenItemStands — something re-issues Interact with alt=false
            // even on Shift+E (probe: alt=False while ZInput "AltPlace"=True, shift physically held). Read the
            // button vanilla uses for alt-interact directly, so we honor the player's keybind and aren't at the
            // mercy of whatever upstream drops the flag. Plain E (AltPlace not held) → false → vanilla/Zen handles.
            bool altInteract = alt || ZInput.GetButton("AltPlace");
            if (!altInteract) return true;
            if (!__instance.HaveAttachment()) return true;

            // 1.0: GetAttachedItem returns the prefab-name stable hash (int); resolve to name.
            int attachHash = __instance.GetAttachedItem();
            string prefab = attachHash != 0 ? (ZNetScene.instance?.GetPrefab(attachHash)?.name ?? "") : "";
            if (string.IsNullOrEmpty(prefab)) return true;
            if (!Plugin.TrophyToPower.ContainsKey(prefab))
            {
                Console.instance?.AddString($"[EnvR] '{prefab}' not in TrophyToPower map");
                return true;
            }

            var player = user as Player;
            if (player == null) return true;

            Plugin.GrantTrophyPower(player, prefab, vfxPos: player.transform.position);
            return false; // trophy stays on stand — shrine remains
        }
    }

    // ZenItemStands' own ItemStand.Interact prefix opens the stand container whenever the `alt` param is false —
    // which it is on our Shift+E claim (the param is mangled upstream). That sibling prefix runs even when ours
    // returns false, so the container pops open alongside the claim. Suppress StandInventory.Open while the
    // alt-interact button is held (the claim gesture). Registered only when ZenItemStands is present, so the
    // forsaken feature still works — and this does nothing — without it.
    [HarmonyPatch]
    class ZenStandOpenSuppressPatch
    {
        static System.Type StandType() => AccessTools.TypeByName("ZenItemStands.StandInventory");
        static bool Prepare() => StandType() != null;
        static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(StandType(), "Open");
        static bool Prefix()
        {
            if (!Plugin.Cfg.Trophies.Enabled) return true;
            // alt-interact held → the player is claiming a forsaken power; don't also open the stand container
            return !ZInput.GetButton("AltPlace");
        }
    }

    // ── Starred monsters always drop a trophy ────────────────────────────────
    // 1★/2★ (Character level >= 2) guarantee their trophy. GenerateDropList runs on the target's owner
    // (server for monsters) → server-authoritative. We find the creature's own trophy drop entry and
    // ensure it's in the generated list.
    [HarmonyPatch(typeof(CharacterDrop), nameof(CharacterDrop.GenerateDropList))]
    static class StarredTrophyDropPatch
    {
        static void Postfix(CharacterDrop __instance, ref System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<GameObject, int>> __result)
        {
            if (!Plugin.Cfg.StarredTrophy.Enabled || __result == null) return;
            var ch = __instance.GetComponent<Character>();
            if (ch == null || ch.GetLevel() < 2) return;   // 2 = 1★, 3 = 2★; 1 = no star
            foreach (var d in __instance.m_drops)
            {
                if (d?.m_prefab == null) continue;
                var idrop = d.m_prefab.GetComponent<ItemDrop>();
                if (idrop?.m_itemData?.m_shared == null
                    || idrop.m_itemData.m_shared.m_itemType != ItemDrop.ItemData.ItemType.Trophy) continue;
                bool present = false;
                foreach (var kv in __result) if (kv.Key == d.m_prefab) { present = true; break; }
                if (!present) __result.Add(new System.Collections.Generic.KeyValuePair<GameObject, int>(d.m_prefab, 1));
                return;   // one trophy is enough
            }
        }
    }

    // ── Bountiful: double cauldron crafting output while the blessing is active ──────────────────
    // Crafting at the cauldron resolves on the local player's client. We record the crafted item's count
    // before the craft, then after a successful cauldron craft add one more batch of whatever was actually
    // produced (including any crafting-skill bonus). Client-side only — MP-correct for SP, host, and dedi.
    [HarmonyPatch(typeof(InventoryGui), "DoCrafting")]
    static class BountifulCauldronPatch
    {
        static string _prefab; static int _quality, _variant, _before = -1;

        static void Prefix(InventoryGui __instance, Player player)
        {
            _before = -1;
            if (!Plugin.BountifulActive || player == null || player != Player.m_localPlayer) return;
            var st = player.GetCurrentCraftingStation();
            if (st == null || !st.gameObject.name.ToLower().Contains("cauldron")) return;
            var recipe  = HarmonyLib.Traverse.Create(__instance).Field("m_craftRecipe").GetValue<Recipe>();
            var upgrade = HarmonyLib.Traverse.Create(__instance).Field("m_craftUpgradeItem").GetValue<ItemDrop.ItemData>();
            if (recipe == null || recipe.m_item == null || upgrade != null) return;   // new crafts only, not upgrades
            _prefab  = recipe.m_item.gameObject.name;
            _quality = 1;
            _variant = HarmonyLib.Traverse.Create(__instance).Field("m_craftVariant").GetValue<int>();
            _before  = CountOwn(player, _prefab);
        }

        static void Postfix(Player player)
        {
            if (_before < 0 || player == null) return;
            string prefab = _prefab; int quality = _quality, variant = _variant, before = _before;
            _before = -1;
            int crafted = CountOwn(player, prefab) - before;
            if (crafted <= 0) return;                                                 // craft didn't actually happen
            player.GetInventory().AddItem(prefab, crafted, quality, variant, 0L, "", false);   // one more batch → 2×
        }

        // count items in the player's own inventory by drop-prefab (bypasses the cache-inclusive CountItems patch)
        static int CountOwn(Player p, string prefab) =>
            p.GetInventory().GetAllItems().Where(i => i.m_dropPrefab != null && i.m_dropPrefab.name == prefab).Sum(i => i.m_stack);
    }

    // ── Bountiful harvest: double Pickable yields (bushes, berries, mushrooms, crops, ground pickups) ─
    // Pickables resolve on the picker's own client, so this keys off the local Plugin.BountifulActive flag —
    // no ZDO/server round-trip, and it works the instant the ritual is cast (unlike the creature-drop path,
    // which runs on the monster's server-side owner). Mirrors the Avarice keystone's extra-drop pattern:
    // vanilla gives the native yield, we drop one more native yield on the ground → 2× total.
    [HarmonyPatch(typeof(Pickable), "Interact")]
    static class BountifulPickablePatch
    {
        // Double the base yield at the source while bountiful is active, so the game's own resource-rate
        // multiplier scales the DOUBLED base (e.g. 3× server → 6) and the yield lands in the inventory the
        // normal way — no extra ground pickup. __state carries the original amount to restore afterward.
        static void Prefix(Pickable __instance, Humanoid character, out int __state)
        {
            __state = -1;
            if (__instance == null || character == null || character != Player.m_localPlayer || !Plugin.BountifulActive) return;
            if (HarmonyLib.Traverse.Create(__instance).Field("m_picked").GetValue<bool>()) return;  // already picked
            __state = __instance.m_amount;
            __instance.m_amount = Mathf.Max(1, __instance.m_amount) * 2;
        }
        static void Postfix(Pickable __instance, int __state)
        {
            if (__state >= 0 && __instance != null) __instance.m_amount = __state;   // restore base yield
        }
    }

    // ── Bed: sleep without changing spawn (Shift+E) ─────────────────────────

    [HarmonyPatch(typeof(Bed), "GetHoverText")]
    [HarmonyPriority(Priority.Last)]
    static class BedHoverTextPatch
    {
        static void Postfix(Bed __instance, ref string __result)
        {
            if (!Plugin.Cfg.Beds.SleepWithoutSpawn) return;
            var profile = Game.instance?.GetPlayerProfile();
            bool isCurrent = profile != null
                && profile.HaveCustomSpawnPoint()
                && Vector3.Distance(profile.GetCustomSpawnPoint(), __instance.transform.position) < 1f;
            if (isCurrent) return;
            __result += "\n[<color=yellow>Shift+E</color>] Sleep only";
        }
    }

    [HarmonyPatch(typeof(Bed), "Interact")]
    static class BedSleepNoSpawnPatch
    {
        static void Prefix()
        {
            if ((Plugin.Cfg.Beds.SleepWithoutSpawn && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
                || Plugin.IsHomesick(Player.m_localPlayer))
                Plugin._suppressSpawnSet = true;
        }
        static void Postfix()
        {
            Plugin._suppressSpawnSet = false;
        }
    }

    // When sleeping without setting spawn, pretend this bed is already current so the sleep path runs.
    [HarmonyPatch(typeof(Bed), "IsCurrent")]
    static class BedIsCurrentPatch
    {
        static bool Prefix(ref bool __result)
        {
            if (!Plugin._suppressSpawnSet) return true;
            __result = true;
            return false;
        }
    }

    // Sleep-only path: vanilla still shows "Spawn point set" though we blocked it — drop that message.
    [HarmonyPatch(typeof(Player), "Message")]
    static class BedSpawnMessagePatch
    {
        static bool Prefix(string msg) => !(Plugin._suppressSpawnSet && msg == "$msg_spawnpointset");
    }

    [HarmonyPatch(typeof(PlayerProfile), "SetCustomSpawnPoint")]
    static class PlayerSetSpawnPointPatch
    {
        static bool Prefix() => !Plugin._suppressSpawnSet;
    }

    // Homesick: wake from a real sleep (SetSleeping true→false, the "good morning" path) → go home.
    [HarmonyPatch(typeof(Player), "SetSleeping")]
    static class WakeHomePatch
    {
        static void Prefix(Player __instance, out bool __state) => __state = __instance.IsSleeping();
        static void Postfix(Player __instance, bool sleep, bool __state)
        {
            if (sleep || !__state || __instance != Player.m_localPlayer || !Plugin.IsHomesick(__instance)) return;
            Plugin.WakeHome(__instance);
        }
    }

    [HarmonyPatch(typeof(Player), "OnDeath")]
    static class HomesickDeathPatch
    {
        static void Prefix(Player __instance)
        {
            if (__instance == Player.m_localPlayer) Plugin.ClearHomesick(__instance);
        }
    }

    // Relog: re-add the Homesick SE if the character data still carries the flag.
    [HarmonyPatch(typeof(Player), "OnSpawned")]
    static class HomesickRelogPatch
    {
        static void Postfix(Player __instance)
        {
            if (__instance == Player.m_localPlayer && __instance.m_customData.ContainsKey(Plugin.HomesickKey))
                Plugin.ApplyHomesickSE(__instance);
        }
    }

    public class SE_Homesick : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            if (m_icon == null)
                m_icon = ZNetScene.instance?.GetPrefab("bed")?.GetComponent<Piece>()?.m_icon;
            if (m_icon == null)
                m_icon = ObjectDB.instance?.GetItemPrefab("Thistle")?.GetComponent<ItemDrop>()?
                         .m_itemData?.m_shared?.m_icons?.FirstOrDefault();
        }
    }

    // ── SE_Bountiful ─────────────────────────────────────────────────────────
    // Purely a visual indicator for the bountiful-harvest ritual (fish icon + countdown). The actual
    // doubling lives in the Pickable/CharacterDrop patches keyed off Plugin.BountifulActive / the ZDO.
    public class SE_Bountiful : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            if (m_icon == null)
                foreach (var cand in new[] { "FishCooked", "FishRaw", "Fish1" })
                {
                    var sprite = ObjectDB.instance?.GetItemPrefab(cand)?.GetComponent<ItemDrop>()?
                                 .m_itemData?.m_shared?.m_icons?.FirstOrDefault();
                    if (sprite != null) { m_icon = sprite; break; }
                }
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, m_ttl - m_time);
            int mins = (int)(remaining / 60), secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }
    }

    // ── SE_GuidingWind ───────────────────────────────────────────────────────

    public class SE_GuidingWind : StatusEffect
    {
        float _windTimer = 0f; // fire immediately on first tick

        public override void Setup(Character character)
        {
            base.Setup(character);
            // Try SE_Finder icon (compass/seeker) then fall through other options
            string[] iconCandidates = { "Rested" };
            foreach (var candidate in iconCandidates)
            {
                var src = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == candidate);
                if (src?.m_icon != null) { m_icon = src.m_icon; Plugin.Log.LogInfo($"[Pilgrim] GuidingWind icon from {candidate}"); break; }
            }
            if (m_icon == null) Plugin.Log.LogWarning("[Pilgrim] GuidingWind: no icon found from any candidate");
            RefreshWind();
        }

        public override void UpdateStatusEffect(float dt)
        {
            base.UpdateStatusEffect(dt);
            _windTimer -= dt;
            if (_windTimer <= 0f)
            {
                _windTimer = 3f;
                RefreshWind();
            }
        }

        public override void Stop()
        {
            base.Stop();
            var em = EnvMan.instance;
            if (em != null)
            {
                em.ResetDebugWind();
                if (em.m_debugEnv == "WarmSnow")
                    em.m_debugEnv = "";
                if (em.m_debugEnv == "DreamWalk" && Plugin.HomeEnvExpiry <= 0f)
                    em.m_debugEnv = "";
                if ((em.m_debugEnv == "LastLight" || em.m_debugEnv == "Twilight_Clear") && Plugin.SeekEnvExpiry <= 0f)
                    em.m_debugEnv = "";
                if (em.m_debugEnv == "VoidWhisper" && Plugin.DungeonEnvExpiry <= 0f)
                    em.m_debugEnv = "";
                Plugin.SeekOverrideTarget = null;
            }
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, m_ttl - m_time);
            int mins = (int)(remaining / 60);
            int secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }

        void RefreshWind()
        {
            var player = m_character as Player;
            if (player == null || EnvMan.instance == null) return;

            Vector3 target;

            if (Plugin.SeekOverrideTarget.HasValue)
            {
                // Dungeon seek mode — track the stored position
                target = Plugin.SeekOverrideTarget.Value;
                Plugin.BroadcastEnv("VoidWhisper", "ThunderStorm");
            }
            else if (Plugin.BossSeekTarget.HasValue)
            {
                // Boss seek mode — use cached position from CompleteSeek RPC response
                target = Plugin.BossSeekTarget.Value;
                Plugin.BroadcastEnv("LastLight", "Twilight_Clear");
            }
            else return;

            Vector3 pos = player.transform.position;
            float angle = Mathf.Atan2(target.x - pos.x, target.z - pos.z) * Mathf.Rad2Deg;
            if (angle < 0) angle += 360f;
            EnvMan.instance.SetDebugWind(angle, 1.0f);
        }
    }

    // ── Harmony: register SE in ObjectDB ────────────────────────────────────

    [HarmonyPatch(typeof(ObjectDB), "Awake")]
    class ObjectDBAwakePatch
    {
        static bool _done = false;

        static void Postfix(ObjectDB __instance)
        {
            if (_done) return;
            _done = true;

            var se = ScriptableObject.CreateInstance<SE_GuidingWind>();
            se.name      = "SE_GuidingWind";
            se.m_name    = "Guiding Wind";
            se.m_tooltip = "The gods guide your path. Follow the wind.";
            se.m_ttl     = 60f; // 1 minute
            se.m_startMessage = "";
            se.m_stopMessage  = "";

            // Leave icon null here — resolved lazily in SE_GuidingWind.Setup once ObjectDB is fully loaded
            __instance.m_StatusEffects.Add(se);
            Plugin.GuidingWindSE = se;
            Plugin.Log.LogInfo($"[EnvR] Registered SE_GuidingWind");

            var ww = ScriptableObject.CreateInstance<SE_WaterWalk>();
            ww.name           = "SE_WaterWalk";
            ww.m_name         = "Still Waters";
            ww.m_tooltip      = "The sea is glass beneath your feet.";
            ww.m_ttl          = 0f;
            ww.m_startMessage = "";
            ww.m_stopMessage  = "";
            __instance.m_StatusEffects.Add(ww);
            Plugin.WaterWalkSE = ww;

            var giant = ScriptableObject.CreateInstance<SE_Giant>();
            giant.name           = "SE_Giant";
            giant.m_name         = "Ymir's Fury";
            giant.m_tooltip      = "You walk as a mountain. Carry more, strike fear.";
            giant.m_ttl          = 180f;
            giant.m_startMessage = "";
            giant.m_stopMessage  = "";
            __instance.m_StatusEffects.Add(giant);
            Plugin.GiantSE = giant;

            var burden = ScriptableObject.CreateInstance<SE_Burden>();
            burden.name           = "SE_Burden";
            burden.m_name         = "Beast of Burden";
            burden.m_tooltip      = "You carry more than any mortal should.";
            burden.m_ttl          = 60f;
            burden.m_startMessage = "";
            burden.m_stopMessage  = "";
            __instance.m_StatusEffects.Add(burden);
            Plugin.BurdenSE = burden;

            var dyrnwyn = ScriptableObject.CreateInstance<SE_LegendaryWeapon>();
            dyrnwyn.name           = "SE_LegendaryWeapon";
            dyrnwyn.m_name         = "Legendary Weapon";
            dyrnwyn.m_tooltip      = "A blade of fire, summoned and bound to flicker out in time.";
            dyrnwyn.m_ttl          = 60f;
            dyrnwyn.m_startMessage = "";
            dyrnwyn.m_stopMessage  = "";
            __instance.m_StatusEffects.Add(dyrnwyn);
            Plugin.LegendarySE = dyrnwyn;

            // Cache SE_Shield from ObjectDB and zero out m_ttlPerItemLevel so
            // the internal SetLevel(0,0) call in AddStatusEffect never resets our TTL.
            var shield = __instance.m_StatusEffects.Find(s => s is SE_Shield) as SE_Shield;
            if (shield != null)
            {
                shield.m_ttlPerItemLevel = 0;
                Plugin.ShieldBubbleSE = shield;

                // Cache the Sphere material from SE_Shield's startEffects prefabs
                // so the campfire ward sphere has it regardless of ritual order.
                foreach (var fx in shield.m_startEffects.m_effectPrefabs)
                {
                    if (fx.m_prefab == null) continue;
                    var r = fx.m_prefab.GetComponentInChildren<Renderer>();
                    if (r != null && r.gameObject.name == "Sphere")
                    {
                        Plugin.WardSphereMat = new Material(r.sharedMaterial);
                        break;
                    }
                }
            }
        }
    }

    public class SE_WaterWalk : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            var src = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == "Rested");
            if (src?.m_icon != null) m_icon = src.m_icon;
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, Plugin.WaterWalkExpiry - Time.time);
            int mins = (int)(remaining / 60);
            int secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }
    }

    public class SE_Giant : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            // Try several icon candidates — something powerful/rage themed
            string[] candidates = { "GP_Yagluth", "GP_Bonemass", "GP_Eikthyr", "SE_Burning", "Rested" };
            foreach (var c in candidates)
            {
                var src = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == c);
                if (src?.m_icon != null) { m_icon = src.m_icon; break; }
            }
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, Plugin.GiantExpiry - Time.time);
            int mins = (int)(remaining / 60);
            int secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }
    }

    public class SE_Burden : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            var belt = ObjectDB.instance?.GetItemPrefab("BeltStrength");
            var icon = belt?.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_icons?.FirstOrDefault();
            if (icon != null) { m_icon = icon; return; }
            // Fallback to a power icon
            foreach (var c in new[] { "GP_Bonemass", "GP_Yagluth", "Rested" })
            {
                var src = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == c);
                if (src?.m_icon != null) { m_icon = src.m_icon; break; }
            }
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, Plugin.BurdenExpiry - Time.time);
            int mins = (int)(remaining / 60);
            int secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }
    }

    public class SE_LegendaryWeapon : StatusEffect
    {
        public override void Setup(Character character)
        {
            base.Setup(character);
            // Try to use the spawned weapon's icon
            var prefab = ZNetScene.instance?.GetPrefab(Plugin._activeLegendaryDef.Prefab);
            var shared = prefab?.GetComponent<ItemDrop>()?.m_itemData?.m_shared;
            if (shared?.m_icons != null && shared.m_icons.Length > 0) { m_icon = shared.m_icons[0]; return; }
            string[] candidates = { "SE_Burning", "GP_Eikthyr", "Rested" };
            foreach (var c in candidates)
            {
                var src = ObjectDB.instance?.m_StatusEffects?.Find(s => s.name == c);
                if (src?.m_icon != null) { m_icon = src.m_icon; break; }
            }
        }

        public override string GetIconText()
        {
            float remaining = Mathf.Max(0f, Plugin.FlamingSwordExpiry - Time.time);
            int mins = (int)(remaining / 60);
            int secs = (int)(remaining % 60);
            return mins > 0 ? $"{mins}m {secs:D2}s" : $"{secs}s";
        }
    }

    // Giant unarmed damage handled by boosting m_unarmedWeapon shared data in ActivateGiant/DeactivateGiant.

    // ── Giant: reduce incoming damage to 10% while active ───────────────────
    [HarmonyPatch(typeof(Character), "RPC_Damage")]
    class GiantDamageResistPatch
    {
        static void Prefix(Character __instance, HitData hit)
        {
            if (__instance != Player.m_localPlayer) return;
            if (Plugin.GiantExpiry <= 0f || Time.time > Plugin.GiantExpiry) return;
            // Fall damage lives in m_damage (flat field), handle separately
            if (hit.m_hitType == HitData.HitType.Fall)
            {
                hit.m_damage.m_damage *= 0.2f;
                return;
            }
            hit.m_damage.m_blunt    *= 0.1f;
            hit.m_damage.m_slash    *= 0.1f;
            hit.m_damage.m_pierce   *= 0.1f;
            hit.m_damage.m_chop     *= 0.1f;
            hit.m_damage.m_pickaxe  *= 0.1f;
            hit.m_damage.m_fire     *= 0.1f;
            hit.m_damage.m_frost    *= 0.1f;
            hit.m_damage.m_lightning *= 0.1f;
            hit.m_damage.m_poison   *= 0.1f;
            hit.m_damage.m_spirit   *= 0.1f;
        }
    }

    // ── Giant: offset water surface so VikingsDoSwim positions character at correct depth ──
    [HarmonyPatch(typeof(WaterVolume), "GetWaterSurface")]
    class GiantWaterSurfacePatch
    {
        static void Postfix(ref float __result)
        {
            if (Plugin.GiantExpiry <= 0f || Time.time >= Plugin.GiantExpiry) return;
            __result -= (Plugin.GiantScale - 1f) * 1.2f;
        }
    }

    // ── Giant: suppress VikingsDoSwim's OnSwimming patch while giant ─────────
    static class VdsSwimSuppressor
    {
        const string VdsGuid = "blacks7ar.VikingsDoSwim";
        static readonly Harmony _h = new Harmony("com.ctogle.pilgrim.vdssuppressor");
        static readonly System.Reflection.MethodInfo _target =
            typeof(Character).GetMethod("OnSwimming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        // Saved VDS patch methods so we can restore them
        static readonly List<(System.Reflection.MethodInfo method, HarmonyPatchType type)> _saved = new();

        internal static void Suppress()
        {
            if (_target == null) return;
            var info = Harmony.GetPatchInfo(_target);
            if (info == null) return;
            _saved.Clear();
            foreach (var p in info.Prefixes)
                if (p.owner == VdsGuid) { _h.Unpatch(_target, p.PatchMethod); _saved.Add((p.PatchMethod, HarmonyPatchType.Prefix)); }
            foreach (var p in info.Postfixes)
                if (p.owner == VdsGuid) { _h.Unpatch(_target, p.PatchMethod); _saved.Add((p.PatchMethod, HarmonyPatchType.Postfix)); }
            foreach (var p in info.Transpilers)
                if (p.owner == VdsGuid) { _h.Unpatch(_target, p.PatchMethod); _saved.Add((p.PatchMethod, HarmonyPatchType.Transpiler)); }
        }

        internal static void Restore()
        {
            if (_target == null) return;
            foreach (var (method, type) in _saved)
            {
                var hm = new HarmonyMethod(method);
                switch (type)
                {
                    case HarmonyPatchType.Prefix:     _h.Patch(_target, prefix: hm);     break;
                    case HarmonyPatchType.Postfix:    _h.Patch(_target, postfix: hm);    break;
                    case HarmonyPatchType.Transpiler: _h.Patch(_target, transpiler: hm); break;
                }
            }
            _saved.Clear();
        }
    }

    // ── Cart: quick release + ritual detection handled in EnvScheduler.Update ──
    // (see EnvScheduler.Update below)

    // ── Cart: Shift+E to upgrade ─────────────────────────────────────────────

    [HarmonyPatch(typeof(Vagon), "Interact")]
    class VagonInteractPatch
    {
        static bool Prefix(Vagon __instance, Humanoid character, bool hold, bool alt)
        {
            if (!Plugin.Cfg.Carts.Enabled) return true;
            if (!alt) return true; // regular E = vanilla (attach/detach)
            var player = character as Player;
            if (player == null) return true;
            CartUpgrade.Upgrade(player, __instance);
            return false;
        }
    }

    // ── Cart: hover text shows Shift+E hint ──────────────────────────────────

    [HarmonyPatch(typeof(Vagon), "GetHoverText")]
    class VagonHoverPatch
    {
        static void Postfix(Vagon __instance, ref string __result)
        {
            if (!Plugin.Cfg.Carts.Enabled) return;
            var nview = __instance.GetComponent<ZNetView>();
            int level = nview?.GetZDO()?.GetInt("ath_cart_level") ?? 0;
            __result = __result.Replace("Cart", level == 0 ? "Cart" : $"Cart - Tier {level}");
            int slots = CartUpgrade.BaseWidth * CartUpgrade.Heights[Mathf.Clamp(level, 0, CartUpgrade.Heights.Length - 1)];

            bool braked = nview?.GetZDO()?.GetBool("ath_cart_brake") ?? false;
            string brakeLabel = braked ? $"[<color=yellow>{Plugin.CartBrakeKey}</color>] <color=orange>Handbrake ON</color>" : $"[<color=yellow>{Plugin.CartBrakeKey}</color>] Handbrake";

            // Level-specific line: reinforced carts show status, upgradeable carts show the cost.
            if (level >= CartUpgrade.Heights.Length - 1)
            {
                __result += $"\n<color=grey>Cart fully reinforced</color>";
            }
            else
            {
                __result += $"\n[<color=yellow>Shift+E</color>] Reinforce cart";
                foreach (var (item, amount) in CartUpgrade.Costs[level])
                    __result += $"\n  {amount}x {CartUpgrade.DisplayName(item)}";
            }

            // Shared footer — applies to every cart regardless of level.
            __result += $"\n{brakeLabel}";
            __result += $"\n[<color=yellow>{Plugin.CartReleaseKey}</color>] Release cart";
        }
    }

    // ── Trophy stand: hover text shows Shift+E hint ──────────────────────────

    [HarmonyPatch(typeof(ItemStand), "GetHoverText")]
    class ItemStandHoverPatch
    {
        // Finalizer runs after ALL other mods' patches — guarantees our line survives
        static System.Exception Finalizer(System.Exception __exception, ItemStand __instance, ref string __result)
        {
            if (Plugin.Cfg.Trophies.Enabled && __instance.HaveAttachment())
            {
                int attachHash = __instance.GetAttachedItem();
                string prefab = attachHash != 0 ? (ZNetScene.instance?.GetPrefab(attachHash)?.name ?? "") : "";
                if (Plugin.TrophyToPower.ContainsKey(prefab) &&
                    !__result.Contains("Shift+E"))
                    __result += "\n[<color=yellow>Shift+E</color>] Claim Forsaken Power";
            }
            return __exception;
        }
    }

    // ── Water walk: keep attached cart at water surface ─────────────────────

    [HarmonyPatch(typeof(Vagon), "Update")]   // 1.0 removed Vagon.FixedUpdate; Update is the per-frame tick
    static class VagonFixedUpdatePatch
    {
        static readonly BindingFlags RF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        internal static readonly Dictionary<ZDOID, Minimap.PinData> _cartPins = new();
        static float _pinUpdateTimer = 0f;
        static readonly Dictionary<ZDOID, (float drag, float angularDrag)> _origDrags = new();

        static System.Reflection.MethodInfo? _addPinMethod;

        internal static void EnsurePin(Vagon vagon)
        {
            if (Minimap.instance == null) return;
            var nview = vagon.GetComponent<ZNetView>();
            if (nview == null || !nview.IsValid()) return;
            var uid = nview.GetZDO()!.m_uid;
            int level = nview.GetZDO()!.GetInt("ath_cart_level");
            string label = level > 0 ? $"Cart - Tier {level}" : "Cart";
            bool attached = vagon.IsAttached(Player.m_localPlayer);

            if (_cartPins.TryGetValue(uid, out var existing) && existing != null)
            {
                if (attached)
                {
                    // Remove pin while towing; it will be re-added when detached
                    Minimap.instance.RemovePin(existing);
                    _cartPins.Remove(uid);
                    return;
                }
                existing.m_pos = vagon.transform.position;
                existing.m_name = label;
                return;
            }

            if (attached) return; // don't pin while towing

            // Remove stale saved pin with same label from a prior session
            var pinsField = typeof(Minimap).GetField("m_pins", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (pinsField?.GetValue(Minimap.instance) is List<Minimap.PinData> pins)
            {
                var stale = pins.Find(p => p.m_name == label && p.m_save);
                if (stale != null) Minimap.instance.RemovePin(stale);
            }

            _addPinMethod ??= typeof(Minimap).GetMethod("AddPin",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_addPinMethod == null) return;
            var paramDefs = _addPinMethod.GetParameters();
            var args = new object[paramDefs.Length];
            args[0] = vagon.transform.position;
            args[1] = (Minimap.PinType)0;  // Icon0 = fire/campfire
            args[2] = label;
            args[3] = true;
            args[4] = false;
            for (int i = 5; i < args.Length; i++)
                args[i] = paramDefs[i].DefaultValue ?? System.Activator.CreateInstance(paramDefs[i].ParameterType);
            var pin = _addPinMethod.Invoke(Minimap.instance, args) as Minimap.PinData;
            if (pin != null) _cartPins[uid] = pin;
        }

        static void Postfix(Vagon __instance)
        {
            var nview = __instance.GetComponent<ZNetView>();
            if (nview == null || !nview.IsValid()) return;

            // Handbrake — apply drag every FixedUpdate on the owner
            if (nview.IsOwner())
            {
                var rb = __instance.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    var uid = nview.GetZDO()!.m_uid;
                    if (!_origDrags.ContainsKey(uid))
                        _origDrags[uid] = (rb.drag, rb.angularDrag);
                    var orig = _origDrags[uid];
                    bool braked = nview.GetZDO()?.GetBool("ath_cart_brake") ?? false;
                    rb.drag        = braked ? 80f : orig.drag;
                    rb.angularDrag = braked ? 80f : orig.angularDrag;
                }
            }

            // Minimap pin — update every 2s to avoid per-frame overhead
            _pinUpdateTimer -= Time.deltaTime;
            if (_pinUpdateTimer > 0f) return;
            _pinUpdateTimer = 2f;
            EnsurePin(__instance);
        }
    }

    // ── Container window auto-resize ────────────────────────────────────────

    // Keep fake container at player position so the auto-close distance check never triggers
    [HarmonyPatch(typeof(InventoryGui), "UpdateContainer")]
    static class FakeCratePositionSyncPatch
    {
        static void Prefix()
        {
            if (Plugin._crateUIOpen && Plugin._fakeCrateGo != null)
            {
                var player = Player.m_localPlayer;
                if (player != null)
                    Plugin._fakeCrateGo.transform.position = player.transform.position;
            }
        }
    }

    [HarmonyPatch(typeof(InventoryGui), "UpdateContainer")]
    static class ContainerWindowResizePatch
    {
        static readonly BindingFlags RF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static int _lastRows = -1;
        static float _defaultH = 0f;
        // Original positions of center-anchored children that live near the panel top
        static readonly string[] _topCenterChildren = { "TakeAll", "StackAll", "createGroupBtn", "sunken", "ContainerScroll" };
        static readonly Dictionary<string, Vector2> _origPos  = new();
        static readonly Dictionary<string, Vector2> _origSize = new();

        static void Postfix(InventoryGui __instance)
        {
            try
            {
                var currentContainer = typeof(InventoryGui).GetField("m_currentContainer", RF)?.GetValue(__instance) as Container;
                if (currentContainer == null) return;
                bool isVagon = currentContainer.GetComponentInParent<Vagon>() != null;
                bool isShip = false;
                if (!isVagon)
                {
                    var ship = currentContainer.GetComponentInParent<Ship>();
                    if (ship != null)
                    {
                        string sn = ship.gameObject.name.ToLower().Replace("(clone)", "").Trim();
                        isShip = ShipStoragePatch.ShipLevels.ContainsKey(sn);
                    }
                }
                bool isCrate = currentContainer.GetComponent<PilgrimCrateMarker>() != null;
                if (!isVagon && !isShip && !isCrate)
                {
                    RestorePanel(__instance);
                    return;
                }

                int rows = currentContainer.GetInventory()?.GetHeight() ?? 3;
                if (rows == _lastRows) return;
                _lastRows = rows;

                var containerGrid = typeof(InventoryGui).GetField("m_containerGrid", RF)?.GetValue(__instance) as InventoryGrid;
                float cellH = 64f;
                var espaceField = typeof(InventoryGrid).GetField("m_elementSpace", RF);
                if (espaceField?.GetValue(containerGrid) is Vector2 es) cellH = es.y;

                RectTransform? panelRt = null;
                var containerFieldVal = typeof(InventoryGui).GetField("m_container", RF)?.GetValue(__instance);
                if (containerFieldVal is RectTransform rt2) panelRt = rt2;
                else if (containerFieldVal is GameObject go) panelRt = go.GetComponent<RectTransform>();
                if (panelRt == null) return;

                // Record original positions once (from first open, before any resize)
                if (_defaultH == 0f)
                {
                    _defaultH = panelRt.sizeDelta.y;
                    for (int i = 0; i < panelRt.childCount; i++)
                    {
                        var ch = panelRt.GetChild(i) as RectTransform;
                        if (ch != null && System.Array.IndexOf(_topCenterChildren, ch.name) >= 0)
                        {
                            _origPos[ch.name]  = ch.anchoredPosition;
                            _origSize[ch.name] = ch.sizeDelta;
                        }
                    }
                }

                float idealH  = rows * cellH + 110f;
                float maxH    = 8 * cellH + 110f; // tier 4 height — tier 5+ scrolls
                float newH    = Mathf.Min(idealH, maxH);
                panelRt.sizeDelta = new Vector2(panelRt.sizeDelta.x, newH);

                // Shift center-anchored top elements so they stay at their original
                // distance from the panel top as the panel grows downward.
                float delta = (newH - _defaultH) / 2f;
                for (int i = 0; i < panelRt.childCount; i++)
                {
                    var ch = panelRt.GetChild(i) as RectTransform;
                    if (ch == null) continue;
                    // ContainerScroll: only resize, never reposition (repositioning pushes it outside the panel)
                    if (ch.name == "ContainerScroll")
                    {
                        if (_origSize.TryGetValue(ch.name, out var os))
                            ch.sizeDelta = new Vector2(os.x, os.y + delta * 2f);
                    }
                    else if (_origPos.TryGetValue(ch.name, out var orig))
                        ch.anchoredPosition = new Vector2(orig.x, orig.y + delta);
                }
            }
            catch (System.Exception ex) { Plugin.Log.LogWarning($"[Resize] {ex.Message}"); }
        }

        static void RestorePanel(InventoryGui gui)
        {
            if (_defaultH == 0f || _lastRows == -1) return;
            var containerFieldVal = typeof(InventoryGui).GetField("m_container", RF)?.GetValue(gui);
            RectTransform? panelRt = null;
            if (containerFieldVal is RectTransform rt) panelRt = rt;
            else if (containerFieldVal is GameObject go) panelRt = go.GetComponent<RectTransform>();
            if (panelRt == null) return;
            panelRt.sizeDelta = new Vector2(panelRt.sizeDelta.x, _defaultH);
            for (int i = 0; i < panelRt.childCount; i++)
            {
                var ch = panelRt.GetChild(i) as RectTransform;
                if (ch == null) continue;
                if (_origPos.TryGetValue(ch.name, out var op))  ch.anchoredPosition = op;
                if (_origSize.TryGetValue(ch.name, out var os)) ch.sizeDelta = os;
            }
            _lastRows = -1;
        }

        internal static void Reset()
        {
            if (InventoryGui.instance != null) RestorePanel(InventoryGui.instance);
            else _lastRows = -1;
        }
    }

    // MoveAll (Take All button) tries to place items at their original grid positions first.
    // If another mod expanded the player inventory height without rebuilding the grid's
    // m_elements array, items from our expanded rows (y>=4) can land at y=4/5 in the player
    // inventory and crash InventoryGrid.UpdateGui via out-of-bounds m_elements access.
    // Fix: invalidate source positions before the move so all items go through auto-place.
    [HarmonyPatch(typeof(Inventory), "MoveAll")]
    static class MoveAllExpandedPatch
    {
        static readonly BindingFlags RF = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo _gpf = typeof(ItemDrop.ItemData).GetField("m_gridPos", RF);
        static readonly FieldInfo _gxf = _gpf?.FieldType.GetField("x", RF);
        static readonly FieldInfo _gyf = _gpf?.FieldType.GetField("y", RF);

        // item → saved (x, y) so we can restore for items that couldn't be moved
        static readonly Dictionary<ItemDrop.ItemData, (int x, int y)> _saved = new();

        static void Prefix(Inventory fromInventory)
        {
            if (!InventorySavePatch.Contains(fromInventory)) return;
            if (_gxf == null || _gyf == null) return;
            _saved.Clear();
            foreach (var item in fromInventory.GetAllItems())
            {
                var gp = _gpf.GetValue(item);
                int ox = (int)_gxf.GetValue(gp), oy = (int)_gyf.GetValue(gp);
                _saved[item] = (ox, oy);
                // Setting x to -1 makes AddItem(item, stack, x, y) fail bounds check → auto-place
                _gxf.SetValue(gp, -1);
                _gpf.SetValue(item, gp);
            }
        }

        static void Postfix(Inventory fromInventory)
        {
            if (_saved.Count == 0) return;
            if (_gxf == null || _gyf == null) { _saved.Clear(); return; }
            // Restore positions only for items still in the source (couldn't be moved)
            foreach (var item in fromInventory.GetAllItems())
            {
                if (!_saved.TryGetValue(item, out var orig)) continue;
                var gp = _gpf.GetValue(item);
                _gxf.SetValue(gp, orig.x);
                _gyf.SetValue(gp, orig.y);
                _gpf.SetValue(item, gp);
            }
            _saved.Clear();
        }
    }

    [HarmonyPatch(typeof(InventoryGui), "Hide")]
    static class ContainerGuiHidePatch
    {
        static void Postfix() => ContainerWindowResizePatch.Reset();
    }

    // ── Cart: upgradeable inventory ──────────────────────────────────────────

    // Container.Awake loads inventory with default height (3). We must resize and reload
    // BEFORE items are considered "loaded" so items at y>=3 aren't dropped.
    [HarmonyPatch(typeof(Container), "Awake")]
    static class ContainerAwakePatch
    {
        static void Postfix(Container __instance)
        {
            if (!Plugin.Cfg.Carts.Enabled) return;
            var vagon = __instance.GetComponentInParent<Vagon>();
            if (vagon == null) return;
            var nview = __instance.GetComponentInParent<ZNetView>();
            if (nview == null || !nview.IsValid()) return;
            var zdo = nview.GetZDO();
            if (zdo == null) return;
            int level = zdo.GetInt("ath_cart_level");
            if (level <= 0) return;
            var inv = __instance.GetInventory();
            if (inv == null) return;
            CartUpgrade.ResizeInventory(inv, level);
            // Reload items from ZDO — the first load used height=3 and dropped items at y>=3
            var bytes = zdo.GetByteArray("items");
            if (bytes != null && bytes.Length > 0)
            {
                var pkg = new ZPackage(bytes);
                inv.Load(pkg);
                Plugin.Log.LogWarning($"[Cart] ContainerAwake: reloaded items at tier {level}");
            }
            InventorySavePatch.CartViews[inv] = nview;
        }
    }

    [HarmonyPatch(typeof(Inventory), "Save")]
    static class InventorySavePatch
    {
        // Carts: read level live from ZDO so remote upgrades are always reflected
        internal static readonly Dictionary<Inventory, ZNetView> CartViews  = new();
        // Ships: level is fixed per vessel type and never changes at runtime
        internal static readonly Dictionary<Inventory, int>      FixedLevels = new();

        internal static int GetLevel(Inventory inv)
        {
            if (CartViews.TryGetValue(inv, out var nview))
                return nview.GetZDO()?.GetInt("ath_cart_level") ?? 0;
            if (FixedLevels.TryGetValue(inv, out int lvl))
                return lvl;
            return 0;
        }

        internal static bool Contains(Inventory inv) =>
            CartViews.ContainsKey(inv) || FixedLevels.ContainsKey(inv);

        static void Prefix(Inventory __instance)
        {
            int level = GetLevel(__instance);
            if (level <= 0) return;
            CartUpgrade.ResizeInventory(__instance, level);
        }
    }

    [HarmonyPatch(typeof(Inventory), "Load", new[] { typeof(ZPackage) })]  // 1.0 added a Load(ZPackage,bool) overload
    static class InventoryLoadPatch
    {
        static readonly BindingFlags _rf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly FieldInfo _itemsField    = typeof(Inventory).GetField("m_items",  BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo _widthField    = typeof(Inventory).GetField("m_width",  BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo _heightField   = typeof(Inventory).GetField("m_height", BindingFlags.Instance | BindingFlags.NonPublic);
        static readonly FieldInfo _gridPosField  = typeof(ItemDrop.ItemData).GetField("m_gridPos", _rf);
        static readonly FieldInfo _gridPosX      = _gridPosField?.FieldType.GetField("x", _rf);
        static readonly FieldInfo _gridPosY      = _gridPosField?.FieldType.GetField("y", _rf);

        static void Prefix(Inventory __instance)
        {
            int level = InventorySavePatch.GetLevel(__instance);
            if (level <= 0) return;
            CartUpgrade.ResizeInventory(__instance, level);
        }

        // After items are loaded, relocate any with out-of-bounds grid positions.
        // These can result from saves made before the CartLevels bug was fixed; if left
        // uncorrected they crash InventoryGrid.UpdateGui via out-of-bounds m_elements access.
        static void Postfix(Inventory __instance)
        {
            if (_itemsField?.GetValue(__instance) is not List<ItemDrop.ItemData> items) return;
            if (_widthField == null || _heightField == null || _gridPosField == null ||
                _gridPosX == null || _gridPosY == null) return;

            int w = (int)_widthField.GetValue(__instance);
            int h = (int)_heightField.GetValue(__instance);

            // Build a set of occupied (x,y) positions so we can find empty ones
            var occupied = new HashSet<(int, int)>();
            foreach (var item in items)
            {
                var pos = _gridPosField.GetValue(item);
                int px = (int)_gridPosX.GetValue(pos), py = (int)_gridPosY.GetValue(pos);
                if (px >= 0 && px < w && py >= 0 && py < h) occupied.Add((px, py));
            }

            foreach (var item in items)
            {
                var pos = _gridPosField.GetValue(item);
                int px = (int)_gridPosX.GetValue(pos), py = (int)_gridPosY.GetValue(pos);
                if (px >= 0 && px < w && py >= 0 && py < h) continue;

                // Find first unoccupied slot
                bool placed = false;
                for (int sy = 0; sy < h && !placed; sy++)
                for (int sx = 0; sx < w && !placed; sx++)
                {
                    if (occupied.Contains((sx, sy))) continue;
                    occupied.Add((sx, sy));
                    _gridPosX.SetValue(pos, sx);
                    _gridPosY.SetValue(pos, sy);
                    _gridPosField.SetValue(item, pos);
                    Plugin.Log.LogInfo($"[EnvR] Relocated '{item.m_shared.m_name}' from ({px},{py}) → ({sx},{sy})");
                    placed = true;
                }
                if (!placed)
                    Plugin.Log.LogWarning($"[EnvR] No empty slot for out-of-bounds item '{item.m_shared.m_name}' ({px},{py}) in {w}x{h} inv");
            }
        }
    }

    [HarmonyPatch(typeof(Vagon), "Awake")]
    class VagonAwakePatch
    {
        static void Postfix(Vagon __instance)
        {
            // ZDO data isn't populated yet in Awake — defer one frame
            __instance.StartCoroutine(RestoreAfterLoad(__instance));
        }

        static System.Collections.IEnumerator RestoreAfterLoad(Vagon vagon)
        {
            yield return null; // wait one frame for ZDO sync
            var nview = vagon.GetComponent<ZNetView>();
            if (nview == null || !nview.IsValid()) yield break;
            int level = nview.GetZDO()?.GetInt("ath_cart_level") ?? 0;
            if (level > 0) CartUpgrade.ApplySize(vagon, level);
            CartUpgrade.ApplyTint(vagon, level);
            var rf2 = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var cont = typeof(Vagon).GetField("m_container", rf2)?.GetValue(vagon) as Container;
            var inv = cont?.GetInventory();
            if (inv != null) InventorySavePatch.CartViews[inv] = nview;
            VagonFixedUpdatePatch.EnsurePin(vagon);
        }
    }

    // ── Ship storage expansion ───────────────────────────────────────────────

    [HarmonyPatch(typeof(Container), "Awake")]
    static class ShipStoragePatch
    {
        // karve: 6×6 (tier-3 cart), vikingship/vikingship_ashlands: 6×6 (doubles default 6×3)
        internal static readonly Dictionary<string, int> ShipLevels = new()
        {
            { "karve",               3 },
            { "vikingship",          3 },
            { "vikingship_ashlands", 3 },
        };

        static void Postfix(Container __instance)
        {
            if (!Plugin.Cfg.Ships.Enabled) return;
            var ship = __instance.GetComponentInParent<Ship>();
            if (ship == null) return;
            string rawName = ship.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            if (!ShipLevels.TryGetValue(rawName, out int level)) return;
            // Resize and register synchronously so InventorySavePatch sees the correct height
            // before any Container.Save that fires during this same Awake frame.
            var invEarly = __instance.GetInventory();
            if (invEarly != null)
            {
                CartUpgrade.ResizeInventory(invEarly, level);
                InventorySavePatch.FixedLevels[invEarly] = level;
            }
            __instance.StartCoroutine(RestoreAfterLoad(__instance, level));
        }

        static System.Collections.IEnumerator RestoreAfterLoad(Container container, int level)
        {
            yield return null; // wait one frame for ZDO sync
            var nview = container.GetComponentInParent<ZNetView>();
            if (nview == null || !nview.IsValid()) yield break;
            var inv = container.GetInventory();
            if (inv == null) yield break;
            // Re-resize in case vanilla re-loaded the inventory between Awake and now.
            CartUpgrade.ResizeInventory(inv, level);
            InventorySavePatch.FixedLevels[inv] = level;
            var bytes = nview.GetZDO()?.GetByteArray("items");
            if (bytes != null && bytes.Length > 0)
                inv.Load(new ZPackage(bytes));
        }
    }

    // ── Ship: last-driven minimap pin ───────────────────────────────────────

    [HarmonyPatch(typeof(Ship), "CustomFixedUpdate")]
    static class ShipPinPatch
    {
        static Minimap.PinData? _shipPin;
        static float _updateTimer;
        static System.Reflection.MethodInfo? _addPinMethod;

        static void Postfix(Ship __instance)
        {
            if (!Plugin.Cfg.Ships.Enabled) return;
            var player = Player.m_localPlayer;
            if (player == null) return;
            if (!__instance.IsPlayerInBoat(player)) return;

            _updateTimer -= Time.fixedDeltaTime;
            if (_updateTimer > 0f) return;
            _updateTimer = 2f;

            if (Minimap.instance == null) return;
            var pos = __instance.transform.position;
            string shipName = __instance.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            string label = shipName switch
            {
                "karve"               => "Karve",
                "vikingship"          => "Longship",
                "vikingship_ashlands" => "Ashlands Longship",
                _                    => "Ship",
            };

            if (_shipPin != null)
            {
                _shipPin.m_pos  = pos;
                _shipPin.m_name = label;
                return;
            }

            // Remove stale saved pin from prior session
            var pinsField = typeof(Minimap).GetField("m_pins", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (pinsField?.GetValue(Minimap.instance) is List<Minimap.PinData> pins)
            {
                foreach (var stale in pins.FindAll(p => p.m_name is "Karve" or "Longship" or "Ashlands Longship" or "Ship" && p.m_save))
                    Minimap.instance.RemovePin(stale);
            }

            _addPinMethod ??= typeof(Minimap).GetMethod("AddPin", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_addPinMethod == null) return;
            var paramDefs = _addPinMethod.GetParameters();
            var args = new object[paramDefs.Length];
            args[0] = pos;
            args[1] = (Minimap.PinType)0;
            args[2] = label;
            args[3] = true;
            args[4] = false;
            for (int i = 5; i < args.Length; i++)
                args[i] = paramDefs[i].DefaultValue ?? System.Activator.CreateInstance(paramDefs[i].ParameterType);
            _shipPin = _addPinMethod.Invoke(Minimap.instance, args) as Minimap.PinData;
        }
    }

    // ── Ship: mountable deck fixture (fire pit / torch) ───────────────────────
    // The player mounts a fixture on a ship by interacting with the mast. It costs either one
    // carryable item (longship/drakkar → the Ironpit item) or a set of resources (karve → the
    // resin torch), refunded on removal — exactly like building and dismantling a piece. The ship
    // ZDO stores the fixture's ZDOID so clients find the instance.
    //
    // The fixture is a static build piece (no ZSyncTransform), so its fuel/lit state syncs through
    // its own Fireplace ZDO and hover-refuel/light work vanilla. We parent its transform under the
    // ship on every client so it rides the deck; the owner nudges the fixture's ZDO position to the
    // ship each tick so it isn't culled when sailing far.
    static class ShipMount
    {
        internal const string ZdoKey     = "pilgrim_firepit";      // ZDOID of the fixture, on the ship ZDO
        internal const string ItemZdoKey = "pilgrim_firepit_item"; // prefab name of a consumed item, for refund
        internal const string PieceZdoKey = "pilgrim_firepit_piece"; // which fixture is mounted (fire_pit_iron / torch piece)
        const string MountName           = "PilgrimDeckMount";

        static ShipsConfig Cfg => Plugin.Cfg.Ships;

        internal static string HullName(Ship ship) =>
            ship.gameObject.name.ToLower().Replace("(clone)", "").Trim();

        // What a given hull can mount, if anything.
        internal struct Spec
        {
            public string  Piece;      // build piece spawned as the deck fixture
            public string  Noun;       // "fire pit" / "torch" — for hover & messages
            public bool    CostIsItem; // true: one carryable item (ItemToken); false: Resources
            public string  ItemToken;  // shared-name token of the carryable item
            public (string prefab, int amount)[] Resources;
            public string  Fuel;       // resource prefab that is the fixture's fuel — NOT refunded on removal
            public bool    StartUnlit; // zero the Fireplace fuel on mount
            public Vector3 Offset;     // fixture local position on the hull
            public Vector3 MastOffset; // interact-volume local position
        }

        static bool IsLater(string n) => n == "vikingship" || n == "vikingship_ashlands";

        // The iron fire pit (carryable-item cost) — longship/drakkar only.
        internal static Spec FirePitSpec(Ship ship)
        {
            bool drakkar = HullName(ship) == "vikingship_ashlands";
            return new Spec
            {
                Piece = "fire_pit_iron", Noun = "fire pit",
                CostIsItem = true, ItemToken = "$item_ironpit", StartUnlit = true, Fuel = "Wood",
                Offset     = drakkar
                    ? new Vector3(Cfg.DrakkarFirePitX, Cfg.DrakkarFirePitY, Cfg.DrakkarFirePitZ)
                    : new Vector3(Cfg.FirePitX, Cfg.FirePitY, Cfg.FirePitZ),
                MastOffset = new Vector3(Cfg.MastX, Cfg.MastY, Cfg.MastZ),
            };
        }

        // The resin torch (resource cost) — karve, and now the later ships too (sits where the fire pit would).
        internal static Spec TorchSpec(Ship ship)
        {
            string n = HullName(ship);
            bool drakkar = n == "vikingship_ashlands";
            // on the later hulls the torch sits where the fire pit would, raised 0.75m (torch base is taller)
            Vector3 off = n == "karve" ? new Vector3(Cfg.TorchX, Cfg.TorchY, Cfg.TorchZ)
                        : drakkar      ? new Vector3(Cfg.DrakkarFirePitX, Cfg.DrakkarFirePitY + 0.75f, Cfg.DrakkarFirePitZ)
                                       : new Vector3(Cfg.FirePitX, Cfg.FirePitY + 0.75f, Cfg.FirePitZ);
            Vector3 mast = n == "karve" ? new Vector3(Cfg.KarveMastX, Cfg.KarveMastY, Cfg.KarveMastZ)
                                        : new Vector3(Cfg.MastX, Cfg.MastY, Cfg.MastZ);
            return new Spec
            {
                Piece = Cfg.KarveTorchPiece, Noun = "torch", CostIsItem = false,
                Resources  = new[] { ("Wood", Cfg.TorchWood), ("Resin", Cfg.TorchResin) },
                Fuel = "Resin", StartUnlit = false, Offset = off, MastOffset = mast,
            };
        }

        // The spec for riding/removal/hover. If a fixture is mounted, resolve it from the recorded piece;
        // otherwise return the hull's primary offer (fire pit on later ships, torch on the karve).
        internal static Spec? GetSpec(Ship ship)
        {
            if (!Cfg.Enabled || ship == null) return null;
            string n = HullName(ship);
            var nv = ship.GetComponent<ZNetView>();
            if (IsAttached(ship) && nv != null && nv.IsValid())
            {
                string piece = nv.GetZDO().GetString(PieceZdoKey, "");
                if (piece == Cfg.KarveTorchPiece) return TorchSpec(ship);
                if (piece == "fire_pit_iron")     return FirePitSpec(ship);
                return n == "karve" ? TorchSpec(ship) : (IsLater(n) ? FirePitSpec(ship) : (Spec?)null); // legacy
            }
            if (IsLater(n) && Cfg.FirePit)    return FirePitSpec(ship);
            if (n == "karve" && Cfg.KarveTorch) return TorchSpec(ship);
            if (IsLater(n) && Cfg.KarveTorch) return TorchSpec(ship);
            return null;
        }

        // Which fixture to mount when the player taps a bare mast: prefer the fire pit if they can afford it,
        // else the torch (so the later ships don't force you back to the karve before you have an iron pit).
        internal static Spec? ChooseForMount(Ship ship, Player player)
        {
            if (!Cfg.Enabled || ship == null) return null;
            if (IsLater(HullName(ship)))
            {
                Spec? fp = Cfg.FirePit ? FirePitSpec(ship) : (Spec?)null;
                Spec? tc = Cfg.KarveTorch ? TorchSpec(ship) : (Spec?)null;
                if (fp != null && CanAfford(player, fp.Value)) return fp;
                if (tc != null && CanAfford(player, tc.Value)) return tc;
                return fp ?? tc;   // nothing affordable → fall through so Attach shows the requirement
            }
            return GetSpec(ship);
        }

        // Hover label for a bare mast ("fire pit or torch" on later ships).
        internal static string OfferNoun(Ship ship)
        {
            if (IsLater(HullName(ship)))
            {
                if (Cfg.FirePit && Cfg.KarveTorch) return "fire pit or torch";
                if (Cfg.FirePit) return "fire pit";
                if (Cfg.KarveTorch) return "torch";
                return "";
            }
            return GetSpec(ship)?.Noun ?? "";
        }

        // Per-tick upkeep: keep the mast interact target present, and keep any attached fixture riding.
        internal static void Tick(Ship ship, Spec spec)
        {
            EnsureMount(ship, spec);
            RideAttached(ship, spec);
        }

        // Invisible interact volume around the mast — created once per ship.
        static void EnsureMount(Ship ship, Spec spec)
        {
            if (ship.transform.Find(MountName) != null) return;
            var go = new GameObject(MountName);
            go.transform.SetParent(ship.transform, worldPositionStays: false);
            go.transform.localPosition = spec.MastOffset;
            int layer = LayerMask.NameToLayer("piece");
            if (layer >= 0) go.layer = layer;           // in the player's interact raycast mask
            var col = go.AddComponent<BoxCollider>();
            col.size      = new Vector3(1.4f, 3.5f, 1.4f);
            col.isTrigger = true;                         // raycast still hits (queriesHitTriggers=true); no physical blocking
            go.AddComponent<ShipMountInteract>().m_ship = ship;
        }

        internal static bool IsAttached(Ship ship)
        {
            var nv = ship.GetComponent<ZNetView>();
            return nv != null && nv.IsValid() && nv.GetZDO().GetZDOID(ZdoKey) != ZDOID.None;
        }

        static GameObject? Attached(Ship ship)
        {
            var nv = ship.GetComponent<ZNetView>();
            if (nv == null || !nv.IsValid()) return null;
            var id = nv.GetZDO().GetZDOID(ZdoKey);
            return id != ZDOID.None ? ZNetScene.instance?.FindInstance(id) : null;
        }

        // If a fixture is attached, make sure it rides the hull (all clients). No spawning here.
        static void RideAttached(Ship ship, Spec spec)
        {
            var nv = ship.GetComponent<ZNetView>();
            if (nv == null || !nv.IsValid()) return;
            var go = Attached(ship);
            if (go == null) return;
            SetupRiding(ship, go, spec);
            if (nv.IsOwner())
            {
                var fnv = go.GetComponent<ZNetView>();
                if (fnv != null && fnv.IsValid()) fnv.GetZDO().SetPosition(ship.transform.position);
            }
        }

        // Make a fixture ride the deck: disable grounding wear, own kinematic RB (so the hover raycast
        // resolves to the fixture not the hull, and its colliders aren't folded into the ship's compound
        // body), parent to the hull, and ignore-collide with the hull so it can't shove it over.
        static void SetupRiding(Ship ship, GameObject go, Spec spec)
        {
            // 0.6.1: suppress smoke on the mounted pit — on a moving deck the smoke pools at the helm and
            // suffocates whoever's steering. Idempotent per ride-tick; already-spawned smoke dissipates on its own.
            foreach (var ss in go.GetComponentsInChildren<SmokeSpawner>())
                if (ss != null && ss.enabled) ss.enabled = false;
            // …but a disabled SmokeSpawner stops ticking while still activeInHierarchy, so Fireplace.IsBlocked()
            // (Time.time - m_lastSpawnTime > 4s) goes true and the fire smothers itself. A deck fire has no roof
            // to check anyway — turn off the cover check so the muted smoke can't extinguish it.
            foreach (var fp in go.GetComponentsInChildren<Fireplace>())
                if (fp != null) fp.m_disableCoverCheck = true;

            var wnt = go.GetComponent<WearNTear>();
            if (wnt != null) wnt.m_noSupportWear = false;

            if (go.GetComponent<Rigidbody>() == null)
            {
                var frb = go.AddComponent<Rigidbody>();
                frb.isKinematic   = true;
                frb.useGravity    = false;
                frb.interpolation = RigidbodyInterpolation.Interpolate;
            }

            if (go.transform.parent != ship.transform)
            {
                go.transform.SetParent(ship.transform, worldPositionStays: false);
                go.transform.localPosition = spec.Offset;
                go.transform.localRotation = Quaternion.identity;

                var shipCols = ship.GetComponentsInChildren<Collider>();
                foreach (var fc in go.GetComponentsInChildren<Collider>())
                    foreach (var sc in shipCols)
                        if (fc != null && sc != null) Physics.IgnoreCollision(fc, sc, true);
            }
        }

        // Does the player have the cost on hand? (Carryable items match on shared-name token — the
        // Ironpit item is a different prefab from the fire_pit_iron piece — resources match by prefab.)
        internal static bool CanAfford(Player player, Spec spec)
        {
            if (player == null) return false;
            var inv = player.GetInventory();
            if (spec.CostIsItem)
                return inv.GetAllItems().Any(i => i.m_shared.m_name == spec.ItemToken);
            foreach (var (prefab, amount) in spec.Resources)
                if (ItemUtil.CountByPrefab(inv, prefab) < amount) return false;
            return true;
        }

        // Human-readable cost, e.g. "an Iron Fire Pit" or "1 Wood, 1 Resin".
        static string CostText(Spec spec)
        {
            if (spec.CostIsItem) return "an Iron Fire Pit";
            return string.Join(", ", spec.Resources.Select(r => $"{r.amount} {CartUpgrade.DisplayName(r.prefab)}"));
        }

        internal static void Attach(Ship ship, Player player, Spec spec)
        {
            var nv = ship.GetComponent<ZNetView>();
            if (nv == null || !nv.IsValid() || IsAttached(ship)) return;

            if (!CanAfford(player, spec))
            { player.Message(MessageHud.MessageType.Center, $"Requires {CostText(spec)}"); return; }

            var prefab = ZNetScene.instance?.GetPrefab(spec.Piece);
            if (prefab == null) { Plugin.Log.LogWarning($"[Pilgrim] Mount piece '{spec.Piece}' not found"); return; }

            nv.ClaimOwnership();
            var go  = Object.Instantiate(prefab, ship.transform.TransformPoint(spec.Offset), ship.transform.rotation);
            var fnv = go.GetComponent<ZNetView>();
            if (fnv == null || !fnv.IsValid()) { Object.Destroy(go); return; }
            if (spec.StartUnlit) fnv.GetZDO().Set(ZDOVars.s_fuel, 0f); // feed it fuel like any fire
            nv.GetZDO().Set(ZdoKey, fnv.GetZDO().m_uid);
            nv.GetZDO().Set(PieceZdoKey, spec.Piece);                   // remember which fixture is mounted

            var inv = player.GetInventory();
            if (spec.CostIsItem)
            {
                var item = inv.GetAllItems().FirstOrDefault(i => i.m_shared.m_name == spec.ItemToken);
                if (item != null)
                {
                    nv.GetZDO().Set(ItemZdoKey, ItemUtil.PrefabName(item)); // remember exactly what to refund
                    inv.RemoveOneItem(item);
                }
            }
            else
            {
                foreach (var (p, amount) in spec.Resources) ItemUtil.RemoveByPrefab(inv, p, amount);
            }

            SetupRiding(ship, go, spec);
            player.Message(MessageHud.MessageType.Center, $"Mounted {spec.Noun}");
            Plugin.Log.LogInfo($"[Pilgrim] Mounted {spec.Noun} on {HullName(ship)}");
        }

        internal static void Detach(Ship ship, Player player, Spec spec)
        {
            var nv = ship.GetComponent<ZNetView>();
            if (nv == null || !nv.IsValid() || !IsAttached(ship)) return;

            nv.ClaimOwnership();
            var go = Attached(ship);
            if (go != null && ZNetScene.instance != null)
            {
                var fnv = go.GetComponent<ZNetView>();
                if (fnv != null && fnv.IsValid()) fnv.ClaimOwnership();
                ZNetScene.instance.Destroy(go);
            }

            var inv = player.GetInventory();
            if (spec.CostIsItem)
            {
                string refund = nv.GetZDO().GetString(ItemZdoKey, "");
                if (string.IsNullOrEmpty(refund)) refund = ResolveItemPrefab(spec.ItemToken);
                if (!string.IsNullOrEmpty(refund)) inv.AddItem(refund, 1, 1, 0, 0L, "", false);
            }
            else
            {
                // Refund the structure, not the fuel (e.g. torch returns its Wood but not its Resin).
                foreach (var (p, amount) in spec.Resources)
                    if (p != spec.Fuel) inv.AddItem(p, amount, 1, 0, 0L, "", false);
            }

            nv.GetZDO().Set(ZdoKey, ZDOID.None);
            nv.GetZDO().Set(ItemZdoKey, "");
            nv.GetZDO().Set(PieceZdoKey, "");
            player.Message(MessageHud.MessageType.Center, $"Removed {spec.Noun}");
            Plugin.Log.LogInfo($"[Pilgrim] Removed {spec.Noun} from {HullName(ship)}");
        }

        // Resolve a carryable item's prefab name from ObjectDB by its shared-name token (fallback
        // refund when the ship ZDO didn't record it, e.g. mounted by an older build).
        static string ResolveItemPrefab(string token)
        {
            var go = ObjectDB.instance?.m_items?.Find(g =>
                g != null && g.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == token);
            return go != null ? go.name : "";
        }
    }

    // Invisible interact target at the mast: tap Use to mount/remove the deck fixture.
    class ShipMountInteract : MonoBehaviour, Hoverable, Interactable
    {
        internal Ship? m_ship;

        public string GetHoverName() => "Mast";
        public float  GetHoverOffset() => 0f;

        public string GetHoverText()
        {
            if (m_ship == null) return "";
            if (ShipMount.IsAttached(m_ship))
            {
                var at = ShipMount.GetSpec(m_ship);
                if (at == null) return "";
                return $"Mast\n[<color=yellow><b>E</b></color>] Remove {at.Value.Noun}";
            }
            string offer = ShipMount.OfferNoun(m_ship);
            if (string.IsNullOrEmpty(offer)) return "";
            return $"Mast\n[<color=yellow><b>E</b></color>] Mount {offer}";
        }

        public bool Interact(Humanoid user, bool hold, bool alt)
        {
            if (hold || m_ship == null || !(user is Player player)) return false;
            if (ShipMount.IsAttached(m_ship))
            {
                var at = ShipMount.GetSpec(m_ship);
                if (at == null) return false;
                ShipMount.Detach(m_ship, player, at.Value);
            }
            else
            {
                var pick = ShipMount.ChooseForMount(m_ship, player);
                if (pick == null) return false;
                ShipMount.Attach(m_ship, player, pick.Value);
            }
            return true;
        }

        public bool UseItem(Humanoid user, ItemDrop.ItemData item) => false;
    }

    [HarmonyPatch(typeof(Ship), "CustomFixedUpdate")]
    static class ShipMountPatch
    {
        static void Postfix(Ship __instance)
        {
            var spec = ShipMount.GetSpec(__instance);
            if (spec == null) return;
            ShipMount.Tick(__instance, spec.Value);
        }
    }

    // ── Cart: drop upgrade materials on destruction ──────────────────────────

    [HarmonyPatch(typeof(WearNTear), "Awake")]
    class VagonDestroyPatch
    {
        static void Postfix(WearNTear __instance)
        {
            if (!Plugin.Cfg.Carts.Enabled) return;
            if (__instance.GetComponent<Vagon>() == null) return;
            __instance.m_onDestroyed += () =>
            {
                var nview = __instance.GetComponent<ZNetView>();
                if (nview == null || !nview.IsValid()) return;
                var uid = nview.GetZDO()!.m_uid;
                if (VagonFixedUpdatePatch._cartPins.TryGetValue(uid, out var pin) && pin != null)
                {
                    Minimap.instance?.RemovePin(pin);
                    VagonFixedUpdatePatch._cartPins.Remove(uid);
                }
                if (!nview.IsOwner()) return;
                int level = nview.GetZDO()?.GetInt("ath_cart_level") ?? 0;
                if (level <= 0) return;
                var scene = ZNetScene.instance;
                if (scene == null) return;
                var pos = __instance.transform.position;
                for (int i = 0; i < level && i < CartUpgrade.Costs.Length; i++)
                {
                    foreach (var (itemName, amount) in CartUpgrade.Costs[i])
                    {
                        var prefab = scene.GetPrefab(itemName);
                        if (prefab == null) continue;
                        for (int n = 0; n < amount; n++)
                            scene.SpawnObject(pos + UnityEngine.Random.insideUnitSphere * 0.5f, UnityEngine.Quaternion.identity, prefab);
                    }
                }
            };

        }
    }

    // ── Harmony: ritual discovery on first-time item pickup ──────────────────

    [HarmonyPatch(typeof(Player), "AddKnownItem")]
    [HarmonyPatch(typeof(Game), "Start")]
    [HarmonyPatch(typeof(StoreGui), nameof(StoreGui.Show))]
    static class TraderInteractPatch
    {
        static void Postfix(Trader trader)
        {
            if (trader == null) return;
            Plugin.MarkTraderMet(trader.transform.position);
        }
    }

    // On disconnect/return-to-menu, a client drops the server's config and reloads its own local file,
    // so a later single-player session uses local settings again.
    [HarmonyPatch(typeof(ZNet), nameof(ZNet.Shutdown))]
    static class PilgrimCfgResetOnShutdownPatch
    {
        static void Prefix()
        {
            bool wasClient = ZNet.instance != null && !ZNet.instance.IsServer();
            if (wasClient && Plugin._serverCfgApplied)
            {
                Plugin._serverCfgApplied = false;
                Plugin.LoadConfig();   // restore local config from disk
            }
        }
    }

    // Server pushes its authoritative config to each client as it connects.
    [HarmonyPatch]
    static class PilgrimOnNewPeerPatch
    {
        static System.Reflection.MethodBase TargetMethod() =>
            typeof(ZoneSystem).GetMethod("OnNewPeer", BindingFlags.NonPublic | BindingFlags.Instance);
        static void Postfix(long peerID)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            Plugin.SendPilgrimCfgToPeer(peerID);
        }
    }

    [HarmonyPatch(typeof(ZNet), "Start")]
    static class GameStartRpcPatch
    {
        static void Postfix()
        {
            Plugin.RegisterShieldBubbleRPC();
            Plugin.RegisterCampfireWardRPC();
            Plugin.RegisterStructureRitualRPC();
            Plugin.RegisterClearMistRPC();
            ZRoutedRpc.instance.Register<Vector3, float>("Pilgrim_SendBird", (_, dir, speed) =>
                Plugin.Scheduler?.SendBird(dir, speed));

            ZRoutedRpc.instance.Register<Vector3, Quaternion, string, float>("Pilgrim_SpawnVfx", (_, pos, rot, prefabName, destroyDelay) =>
            {
                var prefab = ZNetScene.instance?.GetPrefab(prefabName);
                if (prefab == null) return;
                Plugin.SpawnVfxLocal(prefab, pos, rot, destroyDelay);
            });

            ZRoutedRpc.instance.Register<string, string>("Pilgrim_SetEnv", (_, envName, fallback) =>
                Plugin.SetDebugEnvSafe(envName, fallback));

            ZRoutedRpc.instance.Register<float, float>("Pilgrim_SetWind", (_, angle, intensity) =>
                Plugin.ApplyWind(angle, intensity));

            // Server-authoritative config: clients apply whatever the server sends (handler no-ops on the server)
            ZRoutedRpc.instance.Register<ZPackage>("Pilgrim_CfgSync", (_, pkg) => Plugin.RPC_ReceivePilgrimCfg(pkg));

            // Ritual reshuffle: adopt the new generation and scatter the local player's memory.
            ZRoutedRpc.instance.Register<int>("Pilgrim_RitualForget", (_, gen) =>
            {
                Plugin.RitualGeneration = gen;
                var lp = Player.m_localPlayer;
                if (lp != null) Plugin.ForgetAllRituals(lp, showMessage: true);
            });

            // Server-side: look up altar position and reply to requesting peer
            ZRoutedRpc.instance.Register<string, Vector3>("Pilgrim_SeekAltarRequest", (senderPeer, prefabName, refPos) =>
            {
                Vector3 result = Vector3.zero;
                if (ZoneSystem.instance != null &&
                    ZoneSystem.instance.FindClosestLocation(prefabName, refPos, out var loc))
                    result = loc.m_position;
                ZRoutedRpc.instance.InvokeRoutedRPC(senderPeer, "Pilgrim_SeekAltarResponse", result);
            });

            // Client-side: receive altar position and complete the seek ritual
            ZRoutedRpc.instance.Register<Vector3>("Pilgrim_SeekAltarResponse", (_, altarPos) =>
                Plugin.CompleteSeek(altarPos));

            // Server-side: return ALL instances of requested location prefabs
            ZRoutedRpc.instance.Register<ZPackage>("Pilgrim_SeekLocationsRequest", (senderPeer, pkg) =>
            {
                int count = pkg.ReadInt();
                string[] names = new string[count];
                for (int i = 0; i < count; i++) names[i] = pkg.ReadString();

                var allLocs = Plugin.GatherAllLocations(names);
                int totalPairs = 0;
                foreach (var kv in allLocs) totalPairs += kv.Value.Count;

                var reply = new ZPackage();
                reply.Write(totalPairs);
                foreach (var kv in allLocs)
                    foreach (var pos in kv.Value)
                    {
                        reply.Write(kv.Key);
                        reply.Write(pos.x); reply.Write(pos.y); reply.Write(pos.z);
                    }
                ZRoutedRpc.instance.InvokeRoutedRPC(senderPeer, "Pilgrim_SeekLocationsResponse", reply);
            });

            // Client-side: unpack flat (name, pos) pairs and fire callback
            ZRoutedRpc.instance.Register<ZPackage>("Pilgrim_SeekLocationsResponse", (_, pkg) =>
            {
                int totalPairs = pkg.ReadInt();
                var results = new Dictionary<string, List<Vector3>>();
                for (int i = 0; i < totalPairs; i++)
                {
                    string name = pkg.ReadString();
                    var pos = new Vector3(pkg.ReadSingle(), pkg.ReadSingle(), pkg.ReadSingle());
                    if (!results.TryGetValue(name, out var list))
                        results[name] = list = new List<Vector3>();
                    list.Add(pos);
                }
                Plugin._pendingLocationsCallback?.Invoke(results);
                Plugin._pendingLocationsCallback = null;
            });

            // Corpse seek: server finds newest tombstone ZDO for the given playerID
            ZRoutedRpc.instance.Register<long>("Pilgrim_CorpseSeekRequest", (senderPeer, playerID) =>
            {
                var pos = Plugin.FindNewestTombstonePos(playerID);
                ZRoutedRpc.instance.InvokeRoutedRPC(senderPeer, "Pilgrim_CorpseSeekResponse", pos);
            });
            ZRoutedRpc.instance.Register<Vector3>("Pilgrim_CorpseSeekResponse", (_, pos) =>
            {
                var player = Player.m_localPlayer;
                if (player == null) return;
                var msg = Plugin.Cfg.Rituals.Items.GetValueOrDefault("seek_corpse")?.Message
                          ?? "The bones remember. Return to what was lost.";
                Plugin.CompleteCorpseSeek(player, pos, msg);
                Plugin._pendingCorpseCallback = null;
            });

            // Client-side: receive a seek target from the ritual caller and apply locally
            ZRoutedRpc.instance.Register<ZPackage>("Pilgrim_SetSeekTarget", (_, pkg) =>
            {
                string seekType = pkg.ReadString();
                var target = new Vector3(pkg.ReadSingle(), pkg.ReadSingle(), pkg.ReadSingle());
                float duration = pkg.ReadSingle();
                Plugin.ApplySeekTargetLocal(seekType, target, duration);
            });
        }
    }

    // ── Picked items top up an existing cache stack (no manual drag) ─────────────
    // Fires right after a pickup lands in the player inventory (ShowPickupMessage, local player). If the cache
    // already holds a partial stack of the same item, move up to that stack's remaining room out of the
    // inventory and into the cache — so the cache stack fills before a new inventory stack starts. If the cache
    // has NO stack of the item, we leave it in the inventory (first-pickup / discovery behavior is preserved).
    // We only mutate the existing cache stack's count + the player inventory (local ops the mod already does),
    // never the world ItemDrop — so no networking/dupe risk.
    [HarmonyPatch(typeof(Character), nameof(Character.ShowPickupMessage))]
    class CacheStackFillPatch
    {
        static void Postfix(Character __instance, ItemDrop.ItemData item)
        {
            if (!Plugin.Cfg.Cache.Enabled || !Plugin.Cfg.Cache.FillStacksOnPickup) return;
            var player = __instance as Player;
            if (player == null || player != Player.m_localPlayer || item?.m_shared == null) return;
            int maxStack = item.m_shared.m_maxStackSize;
            if (maxStack <= 1) return;                              // non-stackable → nothing to top up
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv == null) return;
            string name = item.m_shared.m_name;
            var cacheStack = crateInv.GetItem(name);
            if (cacheStack == null) return;                        // no existing cache stack → leave in inventory
            int room = maxStack - cacheStack.m_stack;
            if (room <= 0) return;                                 // cache stack already full
            var inv = player.GetInventory();
            // count directly from the item list — bypasses our CountItems patch which folds in cache items
            int have = inv.GetAllItems().Where(i => i.m_shared.m_name == name).Sum(i => i.m_stack);
            int move = System.Math.Min(room, System.Math.Min(have, Mathf.Max(1, item.m_stack)));
            if (move <= 0) return;
            cacheStack.m_stack += move;                            // fill the existing cache stack directly
            inv.RemoveItem(name, move);
            Plugin.SaveCrateInvIfClosed(player, crateInv);
        }
    }

    [HarmonyPatch(typeof(Character), nameof(Character.ShowPickupMessage))]
    class RitualDiscoveryPatch
    {
        static void Postfix(Character __instance, ItemDrop.ItemData item)
        {
            var player = __instance as Player;
            if (player == null || player != Player.m_localPlayer) return;
            if (!Plugin.Cfg.Rituals.Enabled) return;
            string prefab = Plugin.ResolveItemPrefab(item);
            if (string.IsNullOrEmpty(prefab)) return;

            // Auto-grant Eikthyr power on first trophy pickup — no item stand available yet in early game
            if (prefab == "TrophyEikthyr" && string.IsNullOrEmpty(player.GetGuardianPowerName()))
            {
                player.SetGuardianPower("GP_Eikthyr");
                player.Message(MessageHud.MessageType.Center, "Eikthyr's power is yours.");
                Plugin.Log.LogInfo("[Pilgrim] Auto-granted GP_Eikthyr on TrophyEikthyr pickup.");
            }

            Plugin.DiscoverItem(player, prefab);
        }
    }

    // Discovery for items that reach the inventory any other way: chests (ctrl-click, drag, Take All),
    // crafting, trading. Every path ends in Inventory.Changed, so scan the player's inventory there.
    // Gated until this player's OnSpawned has run, so items loaded with the character stay silent
    // (the spawn backfill handles those).
    [HarmonyPatch(typeof(Inventory), "Changed")]
    class RitualDiscoveryInventoryPatch
    {
        static void Postfix(Inventory __instance)
        {
            var player = Player.m_localPlayer;
            if (player == null || Plugin.DiscoveryReadyFor != player || __instance != player.GetInventory()) return;
            if (!Plugin.Cfg.Rituals.Enabled) return;
            foreach (var item in __instance.GetAllItems())
            {
                string prefab = Plugin.ResolveItemPrefab(item);
                if (!string.IsNullOrEmpty(prefab)) Plugin.DiscoverItem(player, prefab);
            }
        }
    }

    // ── Harmony: on load, silently unlock rituals for items already in inventory ──

    // Runs after the backfill below (Priority.Last): from here on, inventory changes announce discoveries.
    [HarmonyPatch(typeof(Player), "OnSpawned")]
    [HarmonyPriority(Priority.Last)]
    class RitualDiscoveryReadyPatch
    {
        static void Postfix(Player __instance)
        {
            if (__instance == Player.m_localPlayer) Plugin.DiscoveryReadyFor = __instance;
        }
    }

    [HarmonyPatch(typeof(Player), "OnSpawned")]
    class RitualBackfillPatch
    {
        static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            Plugin.RegisterCrateRecipe(ObjectDB.instance, ZNetScene.instance);
            if (!Plugin.Cfg.Rituals.Enabled) return;

            // Adopt the world's ritual generation (replicated global key) and forget stale rituals
            // if we were offline during a reshuffle. A fresh character is simply stamped.
            Plugin.RitualGeneration = Plugin.ReadRitualGeneration();
            Plugin.SyncRitualMemory(__instance);

            var inv = __instance.GetInventory();
            if (inv == null) return;

            // Clean up any legendary weapon that persisted through a logout
            if (__instance.m_customData.TryGetValue("ath_legendary_key", out var legKey) &&
                __instance.m_customData.TryGetValue("ath_legendary_expiry", out var legExpStr) &&
                long.TryParse(legExpStr, out var legExp))
            {
                long nowEpoch = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var def = System.Array.Find(Plugin.LegendaryDefs, d => d.Key == legKey);
                if (nowEpoch >= legExp || def.Prefab == null)
                {
                    // Unequip and remove the legendary weapon
                    var staleItem = inv.GetAllItems().FirstOrDefault(i => i.m_dropPrefab?.name == def.Prefab);
                    if (staleItem != null) { __instance.UnequipItem(staleItem); inv.RemoveItem(staleItem); }

                    // Restore original weapon if one was saved
                    __instance.m_customData.TryGetValue("ath_legendary_orig", out var origPrefab);
                    __instance.m_customData.TryGetValue("ath_legendary_orig_level", out var origLevelStr);
                    if (!string.IsNullOrEmpty(origPrefab) && ZNetScene.instance?.GetPrefab(origPrefab) != null)
                    {
                        int.TryParse(origLevelStr, out int origLevel);
                        if (origLevel < 1) origLevel = 1;
                        var restored = inv.AddItem(origPrefab, 1, origLevel, 0, 0L, "", false);
                        if (restored != null) __instance.EquipItem(restored);
                        Plugin.Log.LogInfo($"[Pilgrim] Restored original weapon {origPrefab} q{origLevel}");
                    }

                    __instance.m_customData.Remove("ath_legendary_key");
                    __instance.m_customData.Remove("ath_legendary_expiry");
                    __instance.m_customData.Remove("ath_legendary_orig");
                    __instance.m_customData.Remove("ath_legendary_orig_level");
                    Plugin.Log.LogInfo($"[Pilgrim] Stripped expired legendary {def.Prefab} on load");
                }
                else
                {
                    Plugin._activeLegendaryDef     = def;
                    Plugin._legendaryActiveItem    = inv.GetAllItems().FirstOrDefault(i => i.m_dropPrefab?.name == def.Prefab);
                    Plugin._legendaryActivePrefab  = def.Prefab;
                    Plugin.FlamingSwordExpiry   = Time.time + (legExp - nowEpoch);
                    Plugin.Log.LogInfo($"[Pilgrim] Restored legendary {def.Prefab} with {legExp - nowEpoch}s remaining");
                }
            }

            // "Holding it = knowing it" ritual backfill. This would re-grant rituals the player
            // deliberately forgot (via a reshuffle) on every respawn — so in the hardcore-rediscovery
            // mode (RandomizeMapping on + AutoRelearn off) we run it only ONCE per character (a
            // migration, stamped ath_backfill_done); afterwards rituals are relearned only by actually
            // re-encountering the ingredient. When AutoRelearn is on (default), or the feature is off,
            // it runs every spawn as before.
            bool skipRitualBackfill = Plugin.Cfg.Rituals.RandomizeMapping
                && !Plugin.Cfg.Rituals.AutoRelearn
                && __instance.m_customData.ContainsKey("ath_backfill_done");
            if (!skipRitualBackfill)
                Plugin.BackfillRitualsFromInventory(__instance);
            if (Plugin.Cfg.Rituals.RandomizeMapping)
                __instance.m_customData["ath_backfill_done"] = "1";

            // Cache item-seen backfill always runs every spawn.
            foreach (var invItem in inv.GetAllItems())
            {
                string prefab = invItem.m_dropPrefab?.name ?? "";
                if (string.IsNullOrEmpty(prefab))
                {
                    var go = ObjectDB.instance?.m_items?.Find(
                        g => g.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == invItem.m_shared?.m_name);
                    prefab = go?.name ?? "";
                }
                if (string.IsNullOrEmpty(prefab)) continue;
                __instance.m_customData[Plugin.CrateMetalSeenKey(prefab)] = "1";
            }
        }
    }

    // ── Relinquish all rituals on death ─────────────────────────────────────

    [HarmonyPatch(typeof(Player), "OnDeath")]
    static class PlayerDeathRelinquishPatch
    {
        static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            Plugin.RelinquishAll(__instance);
        }
    }

    // ── Cache survives death: stash before tombstone is packed, restore after ──

    [HarmonyPatch(typeof(Player), "CreateTombStone")]
    static class CacheSurvivesDeathPatch
    {
        static ItemDrop.ItemData? _stashedCache = null;

        static void Prefix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (!(Plugin.Cfg?.Cache?.SurvivesDeath ?? false)) return;
            var inv = __instance.GetInventory();
            _stashedCache = inv.GetAllItems().FirstOrDefault(i => i.m_shared.m_name == "Pilgrim's Cache");
            if (_stashedCache != null)
                inv.RemoveItem(_stashedCache);
        }

        static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (_stashedCache == null) return;
            __instance.GetInventory().AddItem(_stashedCache);
            _stashedCache = null;
        }
    }

    // ── Z hold (3s): relinquish all active rituals ───────────────────────────

    [HarmonyPatch(typeof(Player), "Update")]
    static class RelinquishKeyPatch
    {
        static float _holdTime = 0f;
        static int   _lastTick = -1;

        static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (!Plugin.Cfg.Rituals.Enabled) return;

            // Restore jump force when feather ritual expires naturally
            if (Plugin.FeatherJumpActive && Time.time > Plugin.FeatherRitualExpiry)
            {
                __instance.m_jumpForce /= Plugin.FeatherJumpMult;
                Plugin.FeatherJumpActive = false;
            }

            if (Input.GetKey(Plugin.RelinquishKey) && Plugin.HasAnyActiveRitual(__instance))
            {
                _holdTime += Time.deltaTime;
                int secondsLeft = Mathf.CeilToInt(3f - _holdTime);
                int tick = Mathf.FloorToInt(_holdTime);
                if (tick != _lastTick)
                {
                    _lastTick = tick;
                    if (_holdTime < 3f)
                        __instance.Message(MessageHud.MessageType.TopLeft,
                            $"Relinquish ritual... {secondsLeft}");
                }
                if (_holdTime >= 3f)
                {
                    _holdTime = 0f;
                    _lastTick = -1;
                    Plugin.RelinquishAll(__instance);
                }
            }
            else
            {
                _holdTime = 0f;
                _lastTick = -1;
            }
        }
    }

    [HarmonyPatch(typeof(Player), "Update")]
    static class PlayerHintsTogglePatch
    {

        static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (!Plugin.Cfg.Rituals.Enabled) return;
            bool h = Input.GetKeyDown(Plugin.HintToggleKey);
            bool r = Input.GetKeyDown(Plugin.HintPageKey);
            if (!h && !r) return;

            var hoverObj = __instance.GetHoverObject();
            if (hoverObj == null) return;
            var fp = hoverObj.GetComponentInParent<Fireplace>();
            if (fp == null || !fp.IsBurning()) return;
            string goName = fp.gameObject.name.ToLower().Replace("(clone)", "").Trim();
            if (!System.Array.Exists(Plugin.CampfirePrefabs, p => goName.StartsWith(p))) return;

            if (h)
            {
                Plugin.ShowHintsEnabled = !Plugin.ShowHintsEnabled;
                __instance.Message(MessageHud.MessageType.TopLeft,
                    Plugin.ShowHintsEnabled ? "Offerings shown." : "Offerings hidden.");
            }
            else if (r && Plugin.ShowHintsEnabled)
            {
                Plugin.HintPage++;
            }
        }
    }

    [HarmonyPatch(typeof(MessageHud), nameof(MessageHud.ShowMessage))]
    static class MessageHudTimerPatch
    {
        internal static bool ExtendNextCenter = false;

        static void Postfix(MessageHud __instance, MessageHud.MessageType type)
        {
            if (!ExtendNextCenter) return;
            if (type != MessageHud.MessageType.Center) return;
            ExtendNextCenter = false;
            // Center messages use _crossFadeTextBuffer: two entries (fade-in at time=0, fade-out at time=4).
            // Extend the fade-out duration so the ritual discovery message stays readable longer.
            var bf = BindingFlags.Instance | BindingFlags.NonPublic;
            var bufField = typeof(MessageHud).GetField("_crossFadeTextBuffer", bf);
            if (bufField?.GetValue(__instance) is System.Collections.IList buf && buf.Count > 0)
            {
                var last = buf[buf.Count - 1];
                last?.GetType().GetField("time")?.SetValue(last, 8f);
            }
        }
    }

    // Center messages replace each other instantly, so several discoveries at once (Take All, one item
    // teaching two rituals) would show only the last. Queue them and show each for its full 8 s.
    [HarmonyPatch(typeof(MessageHud), "Update")]
    static class DiscoveryMessageQueue
    {
        const float Hold = 4f;
        static readonly Queue<string> _q = new Queue<string>();
        static float _nextAt;

        internal static void Enqueue(string msg) { _q.Enqueue(msg); Pump(); }

        static void Postfix() => Pump();

        static void Pump()
        {
            if (_q.Count == 0 || Time.time < _nextAt) return;
            var player = Player.m_localPlayer;
            if (player == null) { _q.Clear(); return; }
            MessageHudTimerPatch.ExtendNextCenter = true;
            player.Message(MessageHud.MessageType.Center, _q.Dequeue());
            _nextAt = Time.time + Hold;
        }
    }

    static class ItemUtil
    {
        // m_dropPrefab can be null for some items (e.g. certain creature drops); fall back to ObjectDB lookup
        internal static string PrefabName(ItemDrop.ItemData item)
        {
            if (item.m_dropPrefab != null) return item.m_dropPrefab.name;
            var go = ObjectDB.instance?.m_items?.Find(
                g => g.GetComponent<ItemDrop>()?.m_itemData?.m_shared?.m_name == item.m_shared?.m_name);
            return go?.name ?? "";
        }

        public static int CountByPrefab(Inventory inv, string prefab) =>
            inv.GetAllItems().Where(i => PrefabName(i) == prefab).Sum(i => i.m_stack);

        public static void RemoveByPrefab(Inventory inv, string prefab, int amount)
        {
            foreach (var item in inv.GetAllItems().Where(i => PrefabName(i) == prefab).ToList())
            {
                int take = Mathf.Min(amount, item.m_stack);
                item.m_stack -= take;
                amount -= take;
                if (item.m_stack <= 0) inv.RemoveItem(item);
                if (amount <= 0) break;
            }
        }
    }

    static class CartUpgrade
    {
        internal static string DisplayName(string prefab) => prefab switch {
            "RoundLog"     => "Core Wood",
            "BronzeNails"  => "Bronze Nails",
            "IronNails"    => "Iron Nails",
            "FineWood"     => "Fine Wood",
            "ElderBark"    => "Elder Bark",
            "LinenThread"  => "Linen Thread",
            "BlackMetal"   => "Black Metal",
            "YggdrasilWood"=> "Yggdrasil Wood",
            "AshWood"      => "Ash Wood",
            _              => prefab,
        };

        // Each level adds one row (6 columns wide)
        public const int BaseWidth = 6;
        public static readonly int[] Heights = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13 }; // levels 0-10

        internal static readonly (string item, int amount)[][] Costs = {
            new[] { ("Wood",           20), ("BronzeNails", 20) },  // → level 1
            new[] { ("RoundLog",       20), ("BronzeNails", 20) },  // → level 2  (CoreWood)
            new[] { ("FineWood",       10), ("BronzeNails", 20) },  // → level 3
            new[] { ("FineWood",       20), ("BronzeNails", 20) },  // → level 4
            new[] { ("ElderBark",      20), ("IronNails",   20) },  // → level 5
            new[] { ("Chain",           8), ("IronNails",   20) },  // → level 6
            new[] { ("Silver",         10), ("IronNails",   20) },  // → level 7
            new[] { ("LinenThread",    10), ("BlackMetal",  10), ("IronNails", 20) },  // → level 8
            new[] { ("YggdrasilWood",  20), ("Copper",       5), ("IronNails", 20) },  // → level 9
            new[] { ("AshWood",        20), ("Flametal",     5) },  // → level 10
        };

        // Level tints: wood → bronze → corewood → finewood → finewood+ → elder → iron/chain → silver → black metal → mistlands → ashlands
        static readonly Color[] LevelTints = {
            new Color(1.00f, 1.00f, 1.00f), // 0 — default
            new Color(1.00f, 0.82f, 0.55f), // 1 — bronze warmth
            new Color(0.55f, 0.38f, 0.22f), // 2 — corewood dark brown
            new Color(0.95f, 0.88f, 0.72f), // 3 — finewood light
            new Color(0.88f, 0.78f, 0.58f), // 4 — finewood aged
            new Color(0.40f, 0.45f, 0.35f), // 5 — elder bark dark green-grey
            new Color(0.55f, 0.57f, 0.60f), // 6 — iron/chain grey
            new Color(0.88f, 0.94f, 1.00f), // 7 — silver shimmer
            new Color(0.25f, 0.22f, 0.20f), // 8 — black metal
            new Color(0.45f, 0.55f, 0.75f), // 9 — mistlands blue-purple
            new Color(0.80f, 0.40f, 0.15f), // 10 — ashlands ember orange
        };

        public static void ApplyTint(Vagon vagon, int level)
        {
            level = Mathf.Clamp(level, 0, LevelTints.Length - 1);
            var tint = LevelTints[level];
            foreach (var r in vagon.GetComponentsInChildren<Renderer>(true))
                foreach (var mat in r.materials)
                    if (mat.HasProperty("_Color"))
                        mat.color = tint;
        }

        static readonly BindingFlags _rf = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        static System.Reflection.FieldInfo? _wf, _hf;

        // Silent resize — just sets dimensions, no VFX or panel close. Safe to call before inventory loads.
        public static bool ResizeInventory(Inventory inv, int level)
        {
            level = Mathf.Clamp(level, 0, Heights.Length - 1);
            _wf ??= typeof(Inventory).GetField("m_width",  _rf);
            _hf ??= typeof(Inventory).GetField("m_height", _rf);
            if (_wf == null || _hf == null) return false;
            _wf.SetValue(inv, BaseWidth);
            _hf.SetValue(inv, Heights[level]);
            return true;
        }

        public static void ApplySize(Vagon vagon, int level)
        {
            level = Mathf.Clamp(level, 0, Heights.Length - 1);

            var containerField = typeof(Vagon).GetField("m_container", _rf);
            var container = containerField?.GetValue(vagon) as Container;
            var inv = container?.GetInventory();
            if (inv == null) { Plugin.Log.LogWarning("[EnvR] Could not get cart inventory via m_container"); return; }

            if (!ResizeInventory(inv, level)) { Plugin.Log.LogWarning("[EnvR] Inventory m_width/m_height fields not found"); return; }
            inv.m_onChanged?.Invoke();

            Plugin.BroadcastVfx(vagon.transform.position, "vfx_Place_cart", 0f);

            // Close the panel — player reopens to see new grid size
            var gui = InventoryGui.instance;
            if (gui != null && gui.IsContainerOpen())
                gui.Hide();
        }

        // Item counting/removal delegated to ItemUtil
        public static int CountByPrefab(Inventory inv, string prefab) => ItemUtil.CountByPrefab(inv, prefab);
        public static void RemoveByPrefab(Inventory inv, string prefab, int amount) => ItemUtil.RemoveByPrefab(inv, prefab, amount);

        public static void Upgrade(Player player, Vagon cart, Terminal.ConsoleEventArgs? args = null)
        {
            var nview = cart.GetComponent<ZNetView>();
            if (nview == null) { args?.Context.AddString("Cart has no network view."); return; }

            int level     = nview.GetZDO()?.GetInt("ath_cart_level") ?? 0;
            int nextLevel = level + 1;

            if (nextLevel >= Heights.Length)
            {
                string msg = "The cart is already fully reinforced.";
                if (args != null) args.Context.AddString(msg);
                else player.Message(MessageHud.MessageType.Center, msg);
                return;
            }

            var cost = Costs[level];
            var inv  = player.GetInventory();
            foreach (var (item, amount) in cost)
            {
                int have = CountByPrefab(inv, item);
                if (have < amount)
                {
                    string msg = $"You lack the {DisplayName(item)}.";
                    if (args != null) args.Context.AddString(msg);
                    else player.Message(MessageHud.MessageType.Center, msg);
                    return;
                }
            }
            foreach (var (item, amount) in cost)
                RemoveByPrefab(inv, item, amount);

            nview.ClaimOwnership();
            nview.GetZDO()!.Set("ath_cart_level", nextLevel);
            ApplySize(cart, nextLevel);
            ApplyTint(cart, nextLevel);

            int slots = BaseWidth * Heights[nextLevel];
            string done = "Cart reinforced.";
            if (args != null) args.Context.AddString(done);
            player.Message(MessageHud.MessageType.Center, done);
        }

        public static Vagon? FindNearest(Player player, float maxDist = 5f)
        {
            Vagon? nearest = null;
            float nearestDist = maxDist;
            foreach (var v in Object.FindObjectsOfType<Vagon>())
            {
                float d = Vector3.Distance(player.transform.position, v.transform.position);
                if (d < nearestDist) { nearestDist = d; nearest = v; }
            }
            return nearest;
        }
    }

    // ── EnvScheduler ────────────────────────────────────────────────────────

    public class EnvScheduler : MonoBehaviour
    {
        public bool   Active      = false;
        public float  Probability = 0.6f;
        public List<string> NightPool = new List<string> { "DreamWalk", "VoidWhisper", "MidnightVeil" };
        public List<string> NoonPool  = new List<string> { "Twilight_Clear", "PilgrimDawn", "TropicalHaze" };

        bool    _lastNight;
        bool    _noonRolled;
        string? _setByUs;
        long    _lastNightPeriod = -1;
        long    _lastNoonPeriod  = -1;
        readonly System.Random _rng = new System.Random();

        static readonly KeyCode[] HotbarKeys =
        {
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4,
            KeyCode.Alpha5, KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8
        };


        public void RunDelayed(float delay, System.Action action) => StartCoroutine(DelayedAction(delay, action));

        IEnumerator DelayedAction(float delay, System.Action action)
        {
            yield return new WaitForSeconds(delay);
            action();
        }

        void Update()
        {
            // Tick global ritual cooldown
            if (Plugin.RitualCooldownRemaining > 0f)
                Plugin.RitualCooldownRemaining -= Time.deltaTime;

            // Clear skies: cancel if externally overridden or timer expired
            if (Plugin.ClearSkiesExpiry > 0f)
            {
                var em = EnvMan.instance;
                if (Time.time >= Plugin.ClearSkiesExpiry)
                {
                    if (em != null && em.m_debugEnv == "Clear") Plugin.BroadcastEnv("", "");
                    Plugin.ClearSkiesExpiry = 0f;
                    Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, "The skies begin to darken again.");
                }
                else if (em != null && em.m_debugEnv != "Clear")
                {
                    // Console or another system changed it — respect that and cancel
                    Plugin.ClearSkiesExpiry = 0f;
                }
            }

            // Giant aftermath rain
            if (Plugin.GiantRainExpiry > 0f)
            {
                var em = EnvMan.instance;
                if (Time.time >= Plugin.GiantRainExpiry)
                {
                    if (em != null && em.m_debugEnv == "Rain") Plugin.BroadcastEnv("", "");
                    Plugin.GiantRainExpiry = 0f;
                }
                else if (em != null && em.m_debugEnv != "Rain")
                {
                    Plugin.GiantRainExpiry = 0f;
                }
            }

            // Rain: cancel if externally overridden or timer expired
            if (Plugin.RainExpiry > 0f)
            {
                var em = EnvMan.instance;
                if (Time.time >= Plugin.RainExpiry)
                {
                    if (em != null && em.m_debugEnv == "Rain") Plugin.BroadcastEnv("", "");
                    Plugin.RainExpiry = 0f;
                    Player.m_localPlayer?.Message(MessageHud.MessageType.TopLeft, "The rain passes.");
                }
                else if (em != null && em.m_debugEnv != "Rain")
                {
                    Plugin.RainExpiry = 0f;
                }
            }

            // Altar seek env: LastLight — OR its "Twilight_Clear" fallback (applied when LastLight isn't a
            // registered env). 0.6.1: the old code only recognized "LastLight", so the fallback was never
            // cleared AND the else-branch zeroed the timer on frame one → Twilight_Clear stuck forever.
            if (Plugin.SeekEnvExpiry > 0f)
            {
                var em = EnvMan.instance;
                bool ours = em != null && (em.m_debugEnv == "LastLight" || em.m_debugEnv == "Twilight_Clear");
                if (Time.time >= Plugin.SeekEnvExpiry)
                {
                    if (ours) em.m_debugEnv = "";
                    Plugin.SeekEnvExpiry = 0f;
                }
                else if (em != null && !ours)
                    Plugin.SeekEnvExpiry = 0f;   // player/another source changed the env → stop tracking
            }

            // Dungeon seek env: VoidWhisper
            if (Plugin.DungeonEnvExpiry > 0f)
            {
                var em = EnvMan.instance;
                if (Time.time >= Plugin.DungeonEnvExpiry)
                {
                    if (em != null && em.m_debugEnv == "VoidWhisper") em.m_debugEnv = "";
                    Plugin.DungeonEnvExpiry = 0f;
                }
                else if (em != null && em.m_debugEnv != "VoidWhisper")
                    Plugin.DungeonEnvExpiry = 0f;
            }

            // Home seek env: DreamWalk
            if (Plugin.HomeEnvExpiry > 0f)
            {
                var em = EnvMan.instance;
                if (Time.time >= Plugin.HomeEnvExpiry)
                {
                    if (em != null && em.m_debugEnv == "DreamWalk") em.m_debugEnv = "";
                    Plugin.HomeEnvExpiry = 0f;
                }
                else if (em != null && em.m_debugEnv != "DreamWalk")
                    Plugin.HomeEnvExpiry = 0f;
            }


            if (Plugin.GiantExpiry > 0f && Time.time >= Plugin.GiantExpiry)
            {
                var gp = Player.m_localPlayer;
                if (gp != null) Plugin.DeactivateGiant(gp);
                else { Plugin.GiantExpiry = 0f; Plugin.GiantTargetScale = 1f; }
            }

            if (Plugin.BurdenExpiry > 0f && Time.time >= Plugin.BurdenExpiry)
            {
                var bp = Player.m_localPlayer;
                if (bp != null) Plugin.DeactivateBurden(bp);
                else Plugin.BurdenExpiry = 0f;
            }

            if (Plugin.FlamingSwordExpiry > 0f && Time.time >= Plugin.FlamingSwordExpiry)
            {
                var fp = Player.m_localPlayer;
                if (fp != null) Plugin.DeactivateLegendaryWeapon(fp);
                else Plugin.FlamingSwordExpiry = 0f;
            }

            // Sync local player's target scale into their ZDO so other clients can read it
            var gPlayer = Player.m_localPlayer;
            if (gPlayer != null)
            {
                var localZdo = gPlayer.GetComponent<ZNetView>()?.GetZDO();
                if (localZdo != null)
                    localZdo.Set("ath_scale", Plugin.GiantTargetScale);
            }

            // Lerp ALL players toward their ZDO target scale (covers local + remote)
            foreach (var p in Player.GetAllPlayers())
            {
                if (p == null) continue;
                float target = p.GetComponent<ZNetView>()?.GetZDO()?.GetFloat("ath_scale", 1f) ?? 1f;
                float cur    = p.transform.localScale.x;
                if (Mathf.Approximately(cur, target)) continue;
                float next = Mathf.MoveTowards(cur, target, Time.deltaTime * 0.4f);
                p.transform.localScale = Vector3.one * next;
            }

            if (Plugin.WaterWalkExpiry > 0f)
            {
                if (Time.time >= Plugin.WaterWalkExpiry)
                {
                    Plugin.WaterWalkExpiry = 0f;
                    EnvMan.instance?.ResetDebugWind();
                    var expPlayer = Player.m_localPlayer;
                    if (expPlayer != null)
                    {
                        expPlayer.GetSEMan().RemoveStatusEffect(Plugin.WaterWalkSE?.NameHash() ?? 0);
                        expPlayer.Message(MessageHud.MessageType.TopLeft, "The sea stirs once more.");
                    }
                }
                var wp = Player.m_localPlayer;
                if (wp != null && Plugin.WaterWalkExpiry > 0f)
                {
                    {
                        var rf2 = BindingFlags.Instance | BindingFlags.NonPublic;
                        typeof(Character).GetField("m_inWater",  rf2)?.SetValue(wp, false);
                        typeof(Character).GetField("m_swimming", rf2)?.SetValue(wp, false);

                        var bodyField = typeof(Character).GetField("m_body", rf2);
                        if (bodyField?.GetValue(wp) is Rigidbody rb)
                        {
                            WaterVolume? vol = null;
                            float wl = Floating.GetWaterLevel(wp.transform.position, ref vol);
                            float diff = wl - wp.transform.position.y;
                            bool nearSurface = diff > -0.02f;
                            if (diff > 0.05f && rb.velocity.y <= 0f)
                                rb.velocity = new Vector3(rb.velocity.x, Mathf.Min(diff * 10f, 5f), rb.velocity.z);
                            else if (nearSurface && rb.velocity.y < 0f)
                                rb.velocity = new Vector3(rb.velocity.x, 0f, rb.velocity.z);

                            // Tell the character controller it's on solid ground near the surface
                            if (nearSurface && rb.velocity.y <= 0f)
                            {
                                typeof(Character).GetField("m_groundContact",       rf2)?.SetValue(wp, true);
                                typeof(Character).GetField("m_groundContactNormal", rf2)?.SetValue(wp, Vector3.up);
                            }
                        }
                    }
                }
            }

            var player = Player.m_localPlayer;
            if (player == null) return;

            // Configurable key: instant cart release
            if (Input.GetKeyDown(Plugin.CartReleaseKey))
            {
                // Find any nearby Vagon (cart drags behind player so check generous range)
                Vagon? wagon = null;
                float closest = 15f;
                foreach (var v in Object.FindObjectsOfType<Vagon>())
                {
                    float d = Vector3.Distance(player.transform.position, v.transform.position);
                    if (d < closest) { closest = d; wagon = v; }
                }

                if (wagon != null)
                {
                    wagon.Interact(player, false, false);
                    player.Message(MessageHud.MessageType.TopLeft, "Cart released.");
                }
                else
                {
                    player.Message(MessageHud.MessageType.TopLeft, $"[{Plugin.CartReleaseKey}] No cart nearby.");
                }
            }

            // Toggle cart handbrake (only while attached)
            if (Input.GetKeyDown(Plugin.CartBrakeKey))
            {
                Vagon? brakeTarget = null;
                foreach (var v in Object.FindObjectsOfType<Vagon>())
                    if (v.IsAttached(player)) { brakeTarget = v; break; }

                if (brakeTarget != null)
                {
                    var bnview = brakeTarget.GetComponent<ZNetView>();
                    if (bnview != null && bnview.IsValid())
                    {
                        bnview.ClaimOwnership();
                        bool current = bnview.GetZDO()?.GetBool("ath_cart_brake") ?? false;
                        bnview.GetZDO()!.Set("ath_cart_brake", !current);
                        player.Message(MessageHud.MessageType.TopLeft, !current ? "Handbrake ON." : "Handbrake OFF.");
                    }
                }
            }

            // Number key ritual is handled by UseHotbarItemPatch
        }

        void Start() => StartCoroutine(Loop());

        public void SendBird(Vector3 direction, float speed = 10f)
        {
            var dir = direction.normalized;
            var player = Player.m_localPlayer;

            // Redirect any existing world birds within 150m
            if (player != null)
            {
                foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || mb.GetType().Name != "RandomFlyingBird") continue;
                    if (Vector3.Distance(mb.transform.position, player.transform.position) > 150f) continue;
                    StartCoroutine(DelayedRedirect(mb.gameObject, dir, speed, 10f));
                }
            }

            // Crow sounds at ritual start
            var scene2 = ZNetScene.instance;
            if (scene2 != null && player != null)
            {
                var sfx = scene2.GetPrefab("sfx_crow_death");
                if (sfx != null)
                    for (int s = 0; s < 3; s++)
                        UnityEngine.Object.Instantiate(sfx, player.transform.position + UnityEngine.Random.insideUnitSphere * 3f, Quaternion.identity);
            }

            // Spawn V-formation — 3s base delay so player has time to look up
            const float baseDelay = 3f;
            var right = Vector3.Cross(Vector3.up, dir).normalized;
            Vector3[] offsets = {
                Vector3.zero,
                -right *  3f + dir *  -4f,
                 right *  3f + dir *  -4f,
                -right *  6f + dir *  -8f,
                 right *  6f + dir *  -8f,
                -right *  9f + dir * -12f,
                 right *  9f + dir * -12f,
                -right * 12f + dir * -16f,
                 right * 12f + dir * -16f,
                -right *  2f + dir *  -6f,
                 right *  2f + dir *  -6f,
                -right *  5f + dir * -10f,
                 right *  5f + dir * -10f,
                -right *  8f + dir * -14f,
                 right *  8f + dir * -14f,
                -right * 11f + dir * -18f,
                 right * 11f + dir * -18f,
                -right * 14f + dir * -20f,
                 right * 14f + dir * -20f,
                 Vector3.up  *  4f + dir *  -2f,
                -right *  4f + dir *  -5f + Vector3.up * 1.5f,
                 right *  4f + dir *  -5f + Vector3.up * 1.5f,
                -right *  7f + dir *  -9f + Vector3.up * 1f,
                 right *  7f + dir *  -9f + Vector3.up * 1f,
                -right * 10f + dir * -13f + Vector3.up * 2f,
                 right * 10f + dir * -13f + Vector3.up * 2f,
                -right * 13f + dir * -17f + Vector3.up * 1f,
                 right * 13f + dir * -17f + Vector3.up * 1f,
                -right *  1f + dir *  -3f + Vector3.up * 2.5f,
                 right *  1f + dir *  -3f + Vector3.up * 2.5f,
            };
            for (int i = 0; i < offsets.Length; i++)
                StartCoroutine(SingleBird(dir, speed, offsets[i], baseDelay + i * 0.25f));
        }

        IEnumerator DelayedRedirect(GameObject bird, Vector3 dir, float speed, float delay)
        {
            yield return new WaitForSeconds(delay);
            if (bird != null) StartCoroutine(RedirectWorldBird(bird, dir, speed));
        }

        IEnumerator RedirectWorldBird(GameObject bird, Vector3 dir, float speed)
        {
            if (bird == null) yield break;

            // If bird is landed, swap to flying model before killing the script
            var rf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var mb in bird.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null || mb.GetType().Name != "RandomFlyingBird") continue;
                var flyModel    = mb.GetType().GetField("m_flyingModel", rf)?.GetValue(mb) as GameObject;
                var landModel   = mb.GetType().GetField("m_landedModel", rf)?.GetValue(mb) as GameObject;
                if (flyModel  != null) flyModel.SetActive(true);
                if (landModel != null) landModel.SetActive(false);
                break;
            }

            // Disable only the AI and animation-sync so they stop fighting our redirect.
            // ZSyncTransform must remain enabled — it feeds the bird's moving transform back into
            // the ZDO so the zone updates as the bird flies. If ZSyncTransform is off, the ZDO zone
            // freezes at spawn, RemoveObjects never sweeps it naturally, and when the player walks
            // away the entry becomes a null-gameObject NullRef every frame until they return.
            string[] killTypes = { "RandomFlyingBird", "ZSyncAnimation", "ZSFX" };
            foreach (var mb in bird.GetComponentsInChildren<MonoBehaviour>(true))
                if (mb != null && System.Array.IndexOf(killTypes, mb.GetType().Name) >= 0)
                    mb.enabled = false;
            foreach (var ai in bird.GetComponentsInChildren<BaseAI>(true))
                ai.enabled = false;

            // Set flapping on the now-uncontested animator
            foreach (var comp in bird.GetComponentsInChildren<UnityEngine.Component>())
            {
                var setbool = comp?.GetType().GetMethod("SetBool", new[] { typeof(string), typeof(bool) });
                if (setbool != null) { setbool.Invoke(comp, new object[] { "flapping", true }); break; }
            }
            yield return new WaitForSeconds(0.3f);
            if (bird == null) yield break;

            float elapsed = 0f;
            float wobbleOffset = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            while (bird != null && elapsed < 200f / speed)
            {
                elapsed += Time.deltaTime;
                var right2 = Vector3.Cross(Vector3.up, dir);
                if (right2.sqrMagnitude < 0.001f) right2 = Vector3.right;
                else right2.Normalize();
                Vector3 wobble = right2 * Mathf.Sin(elapsed * 1.3f + wobbleOffset) * 0.4f
                               + Vector3.up * Mathf.Sin(elapsed * 0.9f + wobbleOffset + 1f) * 0.2f;
                bird.transform.position += (dir + wobble) * speed * Time.deltaTime;
                var lookDir = dir + wobble * 0.5f;
                if (lookDir.sqrMagnitude > 0.001f)
                    bird.transform.rotation = Quaternion.LookRotation(lookDir);
                yield return null;
            }
            if (bird != null)
            {
                if (ZNetScene.instance != null)
                {
                    // ZNetScene.Destroy(GameObject) removes from m_instances before destroying.
                    // Compiler resolves instance.Destroy() to inherited static Object.Destroy, so reflect.
                    // Use GetMethods() loop — exact-type GetMethod can return null due to overload resolution.
                    System.Reflection.MethodInfo? dm = null;
                    foreach (var m in typeof(ZNetScene).GetMethods(BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (m.Name != "Destroy") continue;
                        var p = m.GetParameters();
                        if (p.Length == 1 && p[0].ParameterType == typeof(GameObject)) { dm = m; break; }
                    }
                    if (dm != null) dm.Invoke(ZNetScene.instance, new object[] { bird });
                    else Object.Destroy(bird);
                }
                else Object.Destroy(bird);
            }
        }

        IEnumerator SingleBird(Vector3 dir, float speed, Vector3 formationOffset, float delay)
        {
            var scene = ZNetScene.instance;
            if (scene == null) yield break;
            var prefab = scene.GetPrefab("Crow");
            if (prefab == null) yield break;
            var player = Player.m_localPlayer;
            if (player == null) yield break;

            // Initial delay for V stagger
            yield return new WaitForSeconds(delay);

            // Spawn 100m back from the player along the flight path, 15m up
            float altitude = UnityEngine.Random.Range(22f, 28f);
            Vector3 anchor = player.transform.position + Vector3.up * altitude;
            Vector3 spawnPos = anchor - dir * 100f + formationOffset;

            // Instantiate inactive so ZNetView.Awake never fires and ZNetScene never registers it
            prefab.SetActive(false);
            var bird = Object.Instantiate(prefab, spawnPos, Quaternion.LookRotation(dir));
            prefab.SetActive(true);
            // Destroy all network-aware components before activation so their Awake never fires
            string[] killTypes = { "ZNetView", "ZSyncAnimation", "ZSyncTransform", "RandomFlyingBird", "ZSFX" };
            foreach (var mb in bird.GetComponentsInChildren<MonoBehaviour>(true))
                if (mb != null && System.Array.IndexOf(killTypes, mb.GetType().Name) >= 0)
                    Object.DestroyImmediate(mb);
            foreach (var nv in bird.GetComponentsInChildren<ZNetView>(true))
                Object.DestroyImmediate(nv);
            foreach (var ai in bird.GetComponentsInChildren<BaseAI>(true))
                ai.enabled = false;
            bird.SetActive(true);

            // Crow animator has one param: flapping(Bool) — set true for flying
            var animComp = bird.GetComponentsInChildren<UnityEngine.Component>()
                .FirstOrDefault(c => c.GetType().Name == "Animator");
            animComp?.GetType().GetMethod("SetBool", new[] { typeof(string), typeof(bool) })
                     ?.Invoke(animComp, new object[] { "flapping", true });

            // Fly until 150m past the spawn origin (covers player + 50m beyond)
            float elapsed = 0f;
            float wobbleOffset = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            while (bird != null && elapsed < 250f / speed)
            {
                elapsed += Time.deltaTime;
                // Gentle sine wobble perpendicular to flight
                var right2 = Vector3.Cross(Vector3.up, dir);
                if (right2.sqrMagnitude < 0.001f) right2 = Vector3.right;
                else right2.Normalize();
                Vector3 wobble = right2 * Mathf.Sin(elapsed * 1.3f + wobbleOffset) * 0.4f
                               + Vector3.up * Mathf.Sin(elapsed * 0.9f + wobbleOffset + 1f) * 0.2f;
                bird.transform.position += (dir + wobble) * speed * Time.deltaTime;
                var lookDir = dir + wobble * 0.5f;
                if (lookDir.sqrMagnitude > 0.001f)
                    bird.transform.rotation = Quaternion.LookRotation(lookDir);
                yield return null;
            }

            if (bird != null) Object.Destroy(bird);
        }

        IEnumerator Loop()
        {
            yield return new WaitForSeconds(10f);
            while (true)
            {
                yield return new WaitForSeconds(5f);
                if (!Active || EnvMan.instance == null || ZNet.instance == null) continue;

                bool  isNight  = EnvMan.IsNight();
                float tod      = Plugin.GetTod();
                long  dayCount = (long)(ZNet.instance.GetTimeSeconds() / 1800f);

                if (isNight)
                {
                    if (_lastNightPeriod != dayCount)
                    {
                        _lastNightPeriod = dayCount;
                        ClearIfOurs();
                        TrySet(NightPool);
                    }
                }
                else
                {
                    if (_lastNight) ClearIfOurs();

                    if (tod >= 0.47f && tod <= 0.53f && _lastNoonPeriod != dayCount)
                    {
                        _lastNoonPeriod = dayCount;
                        ClearIfOurs();
                        TrySet(NoonPool);
                    }
                }

                _lastNight = isNight;
            }
        }

        void TrySet(List<string> pool)
        {
            if (pool.Count == 0 || _rng.NextDouble() > Probability) return;
            if (Plugin.ClearSkiesExpiry > 0f && Time.time < Plugin.ClearSkiesExpiry) return;
            if (Plugin.RainExpiry > 0f && Time.time < Plugin.RainExpiry) return;
            var pick = pool[_rng.Next(pool.Count)];
            EnvMan.instance.m_debugEnv = pick;
            _setByUs = pick;
        }

        void ClearIfOurs()
        {
            var em = EnvMan.instance;
            if (em != null && em.m_debugEnv == _setByUs)
                em.m_debugEnv = "";
            _setByUs = null;
        }

    }

    // ── Pilgrim's Cache marker (identifies our local-only fake Container) ────

    class PilgrimCrateMarker : MonoBehaviour
    {
        void Update()
        {
            var player = Player.m_localPlayer;
            if (player != null) transform.position = player.transform.position;
        }
    }

    // ── Register PilgrimCrate in ObjectDB + ZNetScene ────────────────────────

    [HarmonyPatch(typeof(ObjectDB), "CopyOtherDB")]
    static class CrateCopyDbPatch
    {
        static void Postfix(ObjectDB __instance)
        {
            Plugin.RegisterCrateItem(__instance);
            Plugin.RegisterCrateRecipe(__instance, ZNetScene.instance);
        }
    }

    // Prevent the crate prefab clone from registering as a live ZNetScene instance.
    // Without this, ZNetScene.OnDestroy would Destroy our prefab go via m_instances cleanup.
    [HarmonyPatch(typeof(ZNetView), "Awake")]
    static class CratePrefabZNetViewPatch
    {
        static bool Prefix() => !Plugin._suppressZNetViewAwake;
    }

    // Re-inject into m_namedPrefabs each time ZNetScene rebuilds (scene transitions)
    // When m_dropPrefab is null on a saved item, Valheim falls back to m_shared.m_name ("Pilgrim's Cache")
    // as the lookup key. Intercept here so UpdateItemHashes() can't wipe it.
    [HarmonyPatch(typeof(ObjectDB), "GetItemPrefab", typeof(string))]
    static class CrateGetItemPrefabPatch
    {
        static void Postfix(string name, ref GameObject __result)
        {
            if (__result == null && (name == "Pilgrim's Cache" || name == "PilgrimCrate") && Plugin._cratePrefabGo != null)
                __result = Plugin._cratePrefabGo;
        }
    }

    // Inventory load resolves items by HASH, not name. After a relog the ObjectDB hash table is rebuilt and can
    // lose our manually-injected crate entry → "Failed to find item prefab <hash>" and the cache item is dropped.
    // _cratePrefabGo is DontDestroyOnLoad so it survives; return it for the crate's hash to prevent the drop.
    [HarmonyPatch(typeof(ObjectDB), "GetItemPrefab", typeof(int))]
    static class CrateGetItemPrefabHashPatch
    {
        static int _crateHash, _nameHash;
        static void Postfix(int hash, ref GameObject __result)
        {
            if (__result != null || Plugin._cratePrefabGo == null) return;
            if (_crateHash == 0) { _crateHash = Plugin.CratePrefabName.GetStableHashCode(); _nameHash = "Pilgrim's Cache".GetStableHashCode(); }
            if (hash == _crateHash || hash == _nameHash) __result = Plugin._cratePrefabGo;
        }
    }

    [HarmonyPatch(typeof(ZNetScene), "Awake")]
    static class CrateZNetScenePatch
    {
        static void Postfix(ZNetScene __instance)
        {
            if (Plugin._cratePrefabGo != null)
                Plugin.AddCrateToZNetScene(Plugin._cratePrefabGo);
            var db = ObjectDB.instance ?? UnityEngine.Object.FindObjectOfType<ObjectDB>();
            Plugin.RegisterCrateItem(db);
            Plugin.RegisterCrateRecipe(db, __instance);
        }
    }

    // ── Make fake Container (no ZNetView) safe ────────────────────────────────

    [HarmonyPatch(typeof(Container), "Awake")]
    static class FakeContainerAwakePatch
    {
        static bool Prefix() => !Plugin._suppressContainerAwake;
    }

    [HarmonyPatch(typeof(Container), "Save")]
    static class FakeContainerSavePatch
    {
        static bool Prefix(Container __instance) =>
            !(Plugin._crateUIOpen && __instance == Plugin._fakeCrateContainer);
    }

    [HarmonyPatch(typeof(Container), "Load")]
    static class FakeContainerLoadPatch
    {
        static bool Prefix(Container __instance) =>
            !(Plugin._crateUIOpen && __instance == Plugin._fakeCrateContainer);
    }

    [HarmonyPatch(typeof(Container), nameof(Container.IsOwner))]
    static class FakeContainerIsOwnerPatch
    {
        static bool Prefix(Container __instance, ref bool __result)
        {
            if (!Plugin._crateUIOpen) return true;
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(Container), "IsInUse")]
    static class FakeContainerIsInUsePatch
    {
        static bool Prefix(Container __instance, ref bool __result)
        {
            if (!Plugin._crateUIOpen) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(Container), "SetInUse")]
    static class FakeContainerSetInUsePatch
    {
        static bool Prefix(Container __instance) => !Plugin._crateUIOpen;
    }

    // ── Open crate on right-click in inventory ────────────────────────────────

    [HarmonyPatch(typeof(Humanoid), "UseItem",
        new System.Type[] { typeof(Inventory), typeof(ItemDrop.ItemData), typeof(bool) })]
    static class CrateUseItemPatch
    {
        static readonly BindingFlags RF = BindingFlags.Instance | BindingFlags.NonPublic;

        static bool Prefix(Humanoid __instance, Inventory inventory, ItemDrop.ItemData item, bool fromInventoryGui)
        {
            if (!(__instance is Player player) || player != Player.m_localPlayer) return true;
            if (item?.m_shared?.m_name != "Pilgrim's Cache") return true;
            if (Plugin._crateUIOpen)
            {
                Plugin.SaveAndCloseCrateUI();
            }
            else
            {
                // Capture whatever container is currently open right now — this is the ground truth.
                var cur = typeof(InventoryGui).GetField("m_currentContainer", RF)
                              ?.GetValue(InventoryGui.instance) as Container;
                Plugin._previousContainer = (cur != null && cur != Plugin._fakeCrateContainer) ? cur : null;
                Plugin.OpenCrateUI(player, item);
            }
            return false;
        }
    }

    // ── Cache contents add to player carry weight ─────────────────────────────

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.GetTotalWeight))]
    static class CrateWeightPatch
    {
        static void Postfix(Inventory __instance, ref float __result)
        {
            if (!(Plugin.Cfg?.Cache?.WeightContents ?? true)) return;
            var player = Player.m_localPlayer;
            if (player == null || player.GetInventory() != __instance) return;
            foreach (var item in __instance.GetAllItems())
            {
                if (item.m_shared.m_name != "Pilgrim's Cache") continue;
                if (item.m_customData.TryGetValue("pilgrim_crate_weight", out var ws)
                    && float.TryParse(ws, System.Globalization.NumberStyles.Float,
                                      System.Globalization.CultureInfo.InvariantCulture, out var w))
                {
                    float scale = Mathf.Clamp01(Plugin.Cfg?.Cache?.WeightScale ?? 1f);
                    __result += w * scale;
                }
            }
        }
    }

    // ── Cache container UI weight display respects weight_scale ──────────────────

    [HarmonyPatch(typeof(InventoryGui), "UpdateContainerWeight")]
    static class CrateContainerWeightDisplayPatch
    {
        static void Postfix(InventoryGui __instance)
        {
            if (Plugin._fakeCrateContainer == null) return;
            var containerField = typeof(InventoryGui).GetField("m_currentContainer", BindingFlags.Instance | BindingFlags.NonPublic);
            if (containerField?.GetValue(__instance) is not Container current || current != Plugin._fakeCrateContainer) return;
            float scale = Mathf.Clamp01(Plugin.Cfg?.Cache?.WeightScale ?? 1f);
            if (Mathf.Approximately(scale, 1f)) return;
            var weightField = typeof(InventoryGui).GetField("m_containerWeight", BindingFlags.Instance | BindingFlags.Public);
            var weightObj = weightField?.GetValue(__instance);
            if (weightObj == null) return;
            float raw = Plugin._crateInventory?.GetTotalWeight() ?? 0f;
            weightObj.GetType().GetProperty("text")?.SetValue(weightObj, Mathf.CeilToInt(raw * scale).ToString());
        }
    }

    // ── Wake barrel Rigidbody on load so it falls to ground ──────────────────────
    // Unity puts Rigidbodies to sleep when placed without velocity; wake it one frame
    // after ZNetView has synced position so gravity can settle it to the terrain.

    // ── Block dropping an active legendary weapon ─────────────────────────────

    [HarmonyPatch(typeof(Humanoid), nameof(Humanoid.DropItem))]
    static class LegendaryDropBlockPatch
    {
        static bool Prefix(Humanoid __instance, ItemDrop.ItemData item, ref bool __result)
        {
            if (!(__instance is Player player) || player != Player.m_localPlayer) return true;
            if (Plugin._legendaryActivePrefab == null) return true;
            if (item.m_dropPrefab?.name != Plugin._legendaryActivePrefab) return true;
            player.Message(MessageHud.MessageType.Center, "You cannot drop a legendary weapon.");
            __result = false;
            return false;
        }
    }

    // Block legendary weapon from being dragged or ctrl+clicked into any non-player inventory.
    [HarmonyPatch(typeof(InventoryGrid), nameof(InventoryGrid.DropItem))]
    static class CrateGridDropBlockPatch
    {
        static bool Prefix(InventoryGrid __instance, ItemDrop.ItemData item)
        {
            if (item?.m_shared?.m_name != "Pilgrim's Cache") return true;
            var player = Player.m_localPlayer;
            if (player == null) return true;
            if (__instance.GetInventory() != player.GetInventory()) return true;
            bool alreadyHasOne = player.GetInventory().GetAllItems()
                .Any(i => i.m_shared.m_name == "Pilgrim's Cache" && i != item);
            if (!alreadyHasOne) return true;
            player.Message(MessageHud.MessageType.Center, "You can only carry one Pilgrim's Cache.");
            return false;
        }
    }

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.MoveItemToThis), new System.Type[] { typeof(Inventory), typeof(ItemDrop.ItemData) })]
    static class CrateMoveBlockPatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item)
        {
            if (item?.m_shared?.m_name != "Pilgrim's Cache") return true;
            var player = Player.m_localPlayer;
            if (player == null) return true;
            if (__instance != player.GetInventory()) return true;
            bool alreadyHasOne = player.GetInventory().GetAllItems()
                .Any(i => i.m_shared.m_name == "Pilgrim's Cache" && i != item);
            if (!alreadyHasOne) return true;
            player.Message(MessageHud.MessageType.Center, "You can only carry one Pilgrim's Cache.");
            return false;
        }
    }

    // Patching InventoryGrid.DropItem (the single entry point for all drag-drop transfers) is the
    // only safe place — MoveItemToThis patches fire too late (item already removed from source).
    [HarmonyPatch(typeof(InventoryGrid), nameof(InventoryGrid.DropItem))]
    static class LegendaryGridDropBlockPatch
    {
        static bool Prefix(InventoryGrid __instance, ItemDrop.ItemData item)
        {
            if (Plugin._legendaryActivePrefab == null) return true;
            if (item.m_dropPrefab?.name != Plugin._legendaryActivePrefab) return true;
            var player = Player.m_localPlayer;
            if (player == null) return true;
            if (__instance.GetInventory() == player.GetInventory()) return true;
            player.Message(MessageHud.MessageType.Center, "You cannot transfer a legendary weapon.");
            return false;
        }
    }

    // Belt: also block MoveItemToThis so ctrl+click (which bypasses DropItem) is covered.
    [HarmonyPatch(typeof(Inventory), nameof(Inventory.MoveItemToThis), new System.Type[] { typeof(Inventory), typeof(ItemDrop.ItemData) })]
    static class LegendaryMoveBlockPatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item)
        {
            if (Plugin._legendaryActivePrefab == null) return true;
            if (item.m_dropPrefab?.name != Plugin._legendaryActivePrefab) return true;
            var player = Player.m_localPlayer;
            if (player == null) return true;
            if (__instance == player.GetInventory()) return true;
            player.Message(MessageHud.MessageType.Center, "You cannot transfer a legendary weapon.");
            return false;
        }
    }

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.MoveItemToThis), new System.Type[] { typeof(Inventory), typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int) })]
    static class LegendaryMoveBlockPatch2
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item)
        {
            if (Plugin._legendaryActivePrefab == null) return true;
            if (item.m_dropPrefab?.name != Plugin._legendaryActivePrefab) return true;
            var player = Player.m_localPlayer;
            if (player == null) return true;
            if (__instance == player.GetInventory()) return true;
            player.Message(MessageHud.MessageType.Center, "You cannot transfer a legendary weapon.");
            return false;
        }
    }

    [HarmonyPatch(typeof(ItemDrop), "Awake")]
    static class CrateWakeOnLoadPatch
    {
        static void Postfix(ItemDrop __instance)
        {
            if (__instance.m_itemData?.m_shared?.m_name != "Pilgrim's Cache") return;
            var rb = __instance.GetComponent<Rigidbody>();
            if (rb == null) return;
            __instance.StartCoroutine(WakeNextFrame(rb));
        }

        static System.Collections.IEnumerator WakeNextFrame(Rigidbody rb)
        {
            yield return null; // wait one frame for ZNetView to sync position
            if (rb != null) rb.WakeUp();
        }
    }

    // ── Cache ammo: use arrows from cache when player inventory runs dry ─────────

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.GetAmmoItem))]
    static class CrateAmmoGetPatch
    {
        static void Postfix(Inventory __instance, string ammoName, ref ItemDrop.ItemData __result)
        {
            if (__result != null) return;
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return;
            var crateInv = Plugin.GetCrateInvForRead(player);
            __result = crateInv?.GetAmmoItem(ammoName);
        }
    }

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveItem),
        new System.Type[] { typeof(ItemDrop.ItemData), typeof(int) })]
    static class CrateAmmoRemovePatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item, int amount, ref bool __result)
        {
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return true;
            if (__instance.ContainsItem(item)) return true;
            // Item is from the cache — remove it there instead
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv == null || !crateInv.ContainsItem(item)) return true;
            crateInv.RemoveItem(item, amount);
            Plugin.SaveCrateInvIfClosed(player, crateInv);
            __result = true;
            return false;
        }
    }

    // ── Ships and carts don't take damage when no player is within 30m ──────────

    [HarmonyPatch(typeof(WearNTear), nameof(WearNTear.ApplyDamage))]
    static class ShipNoPlayerNoDamagePatch
    {
        static bool Prefix(WearNTear __instance)
        {
            if (!Plugin.Cfg.Ships.NoDamageFilter) return true;
            bool isShip = __instance.GetComponentInParent<Ship>() != null;
            bool isCart = __instance.GetComponentInParent<Vagon>() != null;
            if (!isShip && !isCart) return true;
            float radius = Plugin.Cfg.Ships.NoDamageRadius;
            foreach (var player in Player.GetAllPlayers())
            {
                if (Vector3.Distance(player.transform.position, __instance.transform.position) <= radius)
                    return true;
            }
            return false;
        }
    }

    // ── Keys in cache work for doors ─────────────────────────────────────────────

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.HaveItem), new System.Type[] { typeof(string), typeof(bool) })]
    static class CrateHaveItemPatch
    {
        static void Postfix(Inventory __instance, string name, ref bool __result)
        {
            if (__result) return;
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return;
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv != null) __result = crateInv.HaveItem(name);
        }
    }

    // ── Cache contents count as player inventory for crafting ────────────────────

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.CountItems))]
    static class CrateCountForCraftingPatch
    {
        static void Postfix(Inventory __instance, string name, ref int __result)
        {
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return;
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv != null) __result += crateInv.CountItems(name);
        }
    }

    [HarmonyPatch(typeof(Inventory), nameof(Inventory.RemoveItem),
        new System.Type[] { typeof(string), typeof(int), typeof(int), typeof(bool) })]
    static class CrateRemoveForCraftingPatch
    {
        static int _hadBefore;

        static void Prefix(Inventory __instance, string name)
        {
            _hadBefore = 0;
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return;
            // Count directly from item list — bypasses our CountItems patch which includes cache items
            _hadBefore = __instance.GetAllItems().Where(i => i.m_shared.m_name == name).Sum(i => i.m_stack);
        }

        static void Postfix(Inventory __instance, string name, int amount)
        {
            var player = Player.m_localPlayer;
            if (player == null || __instance != player.GetInventory()) return;
            int fromCache = amount - System.Math.Min(_hadBefore, amount);
            if (fromCache <= 0) return;
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv == null) return;
            crateInv.RemoveItem(name, fromCache);
            Plugin.SaveCrateInvIfClosed(player, crateInv);
        }
    }

    // ── Smelt/kiln/furnace/windmill/spinning-wheel input from cache ──────────────
    // Fuel already flows from the cache (OnAddFuel rides the public HaveItem + RemoveItem(string,…) patches —
    // that's why coal/ice work). The INPUT (ore/wood/flax/barley) goes through Smelter.OnAddOre → the private
    // FindCookableItem, which only sees the player's own inventory. Two reasons a postfix on FindCookableItem
    // fails: (1) OnAddOre then needs item.m_dropPrefab for IsItemAllowed + RPC_AddOre, which a deserialized
    // cache item lacks; (2) FindCookableItem is tiny/private and gets inlined into OnAddOre, so the postfix
    // never runs. OnAddOre itself is a Switch.Callback delegate target → never inlined → safe to patch. We top
    // up the player's REAL inventory with one unit from the cache just before OnAddOre runs, let vanilla
    // consume a genuine item (valid prefab), then settle: on success decrement the cache, on failure undo the
    // top-up. All Smelter-based stations share this: smelter, blast furnace, charcoal kiln, windmill (a Smelter
    // with an m_windmill), spinning wheel.
    [HarmonyPatch(typeof(Smelter), "OnAddOre")]
    static class CrateSmeltOrePatch
    {
        static void Prefix(Smelter __instance, Humanoid user, ItemDrop.ItemData item, out string __state)
        {
            __state = null;
            var player = Player.m_localPlayer;
            if (player == null || user != player || item != null) return;   // explicit item → already a real inv item
            var inv = player.GetInventory();
            // if the player already holds a cookable input, vanilla handles it — don't touch the cache
            foreach (var c in __instance.m_conversion)
            {
                var nm0 = c?.m_from?.m_itemData?.m_shared?.m_name;
                if (!string.IsNullOrEmpty(nm0) && inv.GetItem(nm0) != null) return;
            }
            var crateInv = Plugin.GetCrateInvForRead(player);
            if (crateInv == null) return;
            foreach (var c in __instance.m_conversion)
            {
                if (c?.m_from == null) continue;
                var nm = c.m_from.m_itemData?.m_shared?.m_name;
                if (string.IsNullOrEmpty(nm) || crateInv.GetItem(nm) == null) continue;
                // pull one real unit into the player's inventory so vanilla OnAddOre finds a genuine item
                var added = inv.AddItem(c.m_from.gameObject.name, 1, 1, 0, 0L, "", false);
                if (added != null) __state = nm;   // remember the shared name to settle against the cache
                return;
            }
        }

        static void Postfix(string __state, bool __result)
        {
            if (__state == null) return;
            var player = Player.m_localPlayer;
            if (player == null) return;
            if (__result)
            {
                // vanilla consumed our topped-up unit from the inventory → consume it from the cache for real
                var crateInv = Plugin.GetCrateInvForRead(player);
                if (crateInv != null) { crateInv.RemoveItem(__state, 1); Plugin.SaveCrateInvIfClosed(player, crateInv); }
            }
            else
            {
                // the add didn't happen (station full, bad item, …) → undo the top-up, leave the cache alone
                player.GetInventory().RemoveItem(__state, 1);
            }
        }
    }

    // ── Block crafting a second cache + per-quality upgrade requirements ─────────

    [HarmonyPatch(typeof(Player), nameof(Player.HaveRequirements),
        new System.Type[] { typeof(Recipe), typeof(bool), typeof(int), typeof(int) })]
    static class CrateCraftLimitPatch
    {
        static bool Prefix(Player __instance, Recipe recipe, bool discover, int qualityLevel, int amount, ref bool __result)
        {
            if (recipe != Plugin._crateRecipe) return true;

            if (qualityLevel <= 1)
            {
                // Block second cache
                if (__instance.GetInventory().GetAllItems().Any(i => i.m_shared.m_name == "Pilgrim's Cache"))
                { __result = false; return false; }
                // Check craft cost directly — bypass m_resources which may be swapped for UI display
                __result = __instance.GetInventory().CountItems("Copper")       >= 10 * amount &&
                           __instance.GetInventory().CountItems("LeatherScraps") >=  6 * amount;
                return false;
            }

            // Upgrade — check the right metal for this quality level
            if (qualityLevel >= Plugin.CrateUpgrades.Length) { __result = false; return false; }
            var (prefab, needed) = Plugin.CrateUpgrades[qualityLevel];
            __result = !string.IsNullOrEmpty(prefab) &&
                       __instance.GetInventory().CountItems(prefab) >= needed * amount;
            return false;
        }
    }

    // ── Consume the right upgrade metal ───────────────────────────────────────

    [HarmonyPatch(typeof(Player), nameof(Player.ConsumeResources))]
    static class CrateUpgradeConsumePatch
    {
        static bool Prefix(Player __instance, Piece.Requirement[] requirements, int qualityLevel, int itemQuality, int multiplier)
        {
            if (Plugin._crateRecipe == null || requirements != Plugin._crateRecipe.m_resources) return true;
            if (qualityLevel <= 1)
            {
                // Consume craft cost directly
                __instance.GetInventory().RemoveItem("Copper",       10 * multiplier);
                __instance.GetInventory().RemoveItem("LeatherScraps", 6 * multiplier);
                return false;
            }
            if (qualityLevel >= Plugin.CrateUpgrades.Length) return false;
            var (prefab, amount) = Plugin.CrateUpgrades[qualityLevel];
            if (!string.IsNullOrEmpty(prefab))
                __instance.GetInventory().RemoveItem(prefab, amount * multiplier);
            return false;
        }
    }

    // ── Preserve cache contents across forge upgrades ─────────────────────────
    // DoCrafting removes the old item and AddItems a fresh one, losing m_customData.

    [HarmonyPatch(typeof(InventoryGui), "DoCrafting")]
    static class CrateUpgradeDataPreservePatch
    {
        static Dictionary<string, string>? _saved;

        static bool Prefix(InventoryGui __instance)
        {
            _saved = null;
            var fCraftUpgrade = typeof(InventoryGui).GetField("m_craftUpgradeItem", BindingFlags.Instance | BindingFlags.NonPublic);
            var fCraftRecipe  = typeof(InventoryGui).GetField("m_craftRecipe",      BindingFlags.Instance | BindingFlags.NonPublic);
            var upgradeItem   = fCraftUpgrade?.GetValue(__instance) as ItemDrop.ItemData;
            var craftRecipe   = fCraftRecipe?.GetValue(__instance) as Recipe;

            // Block crafting a second cache even when NoCostCheat is active
            if (upgradeItem == null && craftRecipe == Plugin._crateRecipe)
            {
                var player = Player.m_localPlayer;
                if (player != null && player.GetInventory().GetAllItems()
                        .Any(i => i.m_shared.m_name == "Pilgrim's Cache"))
                {
                    player.Message(MessageHud.MessageType.Center, "You already carry a Pilgrim's Cache.");
                    return false;
                }
            }

            if (upgradeItem?.m_shared?.m_name == "Pilgrim's Cache")
                _saved = new Dictionary<string, string>(upgradeItem.m_customData);
            return true;
        }

        static void Postfix(Player player)
        {
            if (_saved == null || player == null) return;
            var newItem = player.GetInventory().GetAllItems()
                .FirstOrDefault(i => i.m_shared.m_name == "Pilgrim's Cache");
            if (newItem != null)
                foreach (var kv in _saved)
                    newItem.m_customData[kv.Key] = kv.Value;
            _saved = null;
        }
    }

    // ── Show correct upgrade requirements in crafting UI ──────────────────────
    // Patch SetupRequirementList directly: it reads m_selectedRecipe.Recipe.m_resources at the top,
    // so swap m_resources in a Prefix — it already runs after m_selectedRecipe is fully set.

    [HarmonyPatch(typeof(InventoryGui), "SetupRequirementList")]
    static class CrateUpgradeUIRequirementsPatch
    {
        static readonly FieldInfo _fSelectedRecipe = typeof(InventoryGui).GetField("m_selectedRecipe", BindingFlags.Instance | BindingFlags.NonPublic);

        static void Prefix(InventoryGui __instance, int quality)
        {
            if (Plugin._crateRecipe == null || Plugin._crateCraftResources == null) return;

            var selected = _fSelectedRecipe?.GetValue(__instance);
            var craftRecipe = selected?.GetType().GetProperty("Recipe")?.GetValue(selected) as Recipe;
            if (craftRecipe != Plugin._crateRecipe) return;

            var upgradeItem = selected?.GetType().GetProperty("ItemData")?.GetValue(selected) as ItemDrop.ItemData;

            if (upgradeItem?.m_shared?.m_name == "Pilgrim's Cache")
            {
                int targetQuality = upgradeItem.m_quality + 1;
                if (targetQuality < 2 || targetQuality >= Plugin.CrateUpgrades.Length)
                { Plugin._crateRecipe.m_resources = Plugin._crateCraftResources; return; }

                var (prefab, amount) = Plugin.CrateUpgrades[targetQuality];
                var resItem = ObjectDB.instance?.GetItemPrefab(prefab)?.GetComponent<ItemDrop>();
                if (resItem == null) { Plugin._crateRecipe.m_resources = Plugin._crateCraftResources; return; }

                // GetAmount(q>1) = (q-1)*m_amountPerLevel; amounts chosen so amount/(targetQ-1) is exact
                int amountPerLevel = amount / (targetQuality - 1);
                Plugin._crateRecipe.m_resources = new Piece.Requirement[]
                {
                    new Piece.Requirement { m_resItem = resItem, m_amount = 0, m_amountPerLevel = amountPerLevel },
                };
            }
            else
            {
                Plugin._crateRecipe.m_resources = Plugin._crateCraftResources;
            }
        }
    }

    // ── One Pilgrim's Cache per player ────────────────────────────────────────

    [HarmonyPatch(typeof(Humanoid), nameof(Humanoid.Pickup))]
    static class CratePickupLimitPatch
    {
        static bool Prefix(Humanoid __instance, GameObject go)
        {
            if (!(__instance is Player player) || player != Player.m_localPlayer) return true;
            var drop = go?.GetComponent<ItemDrop>();
            if (drop?.m_itemData?.m_shared?.m_name != "Pilgrim's Cache") return true;
            bool alreadyHasOne = player.GetInventory().GetAllItems()
                .Any(i => i.m_shared.m_name == "Pilgrim's Cache");
            if (alreadyHasOne)
            {
                player.Message(MessageHud.MessageType.Center, "You can only carry one Pilgrim's Cache.");
                return false;
            }
            return true;
        }
    }

    // ── Save crate contents when inventory GUI closes ─────────────────────────

    [HarmonyPatch(typeof(InventoryGui), nameof(InventoryGui.Hide))]
    static class CrateGuiHidePatch
    {
        static void Prefix()  => Plugin._hidingInventory = true;
        static void Postfix() { Plugin.SaveAndCloseCrateUI(); Plugin._hidingInventory = false; }
    }

    // Auto-open cache when player opens inventory alone; restore previous container when cache closes
    [HarmonyPatch(typeof(InventoryGui), nameof(InventoryGui.Show))]
    static class CrateAutoOpenPatch
    {
        static void Postfix(InventoryGui __instance, Container container)
        {
            if (Plugin._openingCrateUI) return;
            var player = Player.m_localPlayer;
            if (player == null) return;

            // Opening near a real container (chest/cart/ship) — remember it so we can restore after cache closes.
            // If cache happened to auto-open during this show sequence (e.g. Show(null) fired before Show(chest)),
            // close it silently now — no restore, the real container takes over.
            if (container != null && container != Plugin._fakeCrateContainer)
            {
                if (Plugin._crateUIOpen)
                {
                    Plugin._previousContainer = null;
                    Plugin.SaveAndCloseCrateUI();
                }
                Plugin._previousContainer = container;
                return;
            }

            // Solo inventory open (no container) — auto-open cache if player has one
            if (container == null)
            {
                Plugin._previousContainer = null;
                var cacheItem = Plugin.FindCacheItem(player);
                if (cacheItem == null) return;
                Plugin._openingCrateUI = true;
                Plugin.OpenCrateUI(player, cacheItem);
                Plugin._openingCrateUI = false;
            }
        }
    }

    // Close crate UI if the crate item is removed from inventory (dropped, traded, etc.)
    [HarmonyPatch(typeof(Inventory), "RemoveItem", new System.Type[] { typeof(ItemDrop.ItemData) })]
    static class CrateItemRemovedPatch
    {
        static void Postfix(ItemDrop.ItemData item)
        {
            if (item == Plugin._crateItem)
                Plugin.SaveAndCloseCrateUI();
        }
    }

    // ── Filter items added to the crate inventory ─────────────────────────────

    static class CrateFilter
    {
    internal static bool Allow(Inventory inv, ItemDrop.ItemData item, int x = -1, int y = -1)
    {
        var player = Player.m_localPlayer;
        string prefab = ItemUtil.PrefabName(item);

        if (item.m_shared.m_name == "Pilgrim's Cache") return false;

        // Allow stacking onto an existing slot of the same material
        bool mergingExisting;
        if (x >= 0 && y >= 0)
        {
            var atSlot = inv.GetItemAt(x, y);
            mergingExisting = atSlot != null && ItemUtil.PrefabName(atSlot) == prefab;
        }
        else
        {
            var existing = inv.GetAllItems().FirstOrDefault(i => ItemUtil.PrefabName(i) == prefab);
            mergingExisting = existing != null && existing.m_stack < existing.m_shared.m_maxStackSize;
        }
        if (!mergingExisting && inv.GetAllItems().Any(i => ItemUtil.PrefabName(i) == prefab))
        {
            player?.Message(MessageHud.MessageType.Center, "The cache already holds one stack of that.");
            return false;
        }

        return true;
    }
    } // end CrateFilter

    // Drag-and-drop path: 1.0 replaced AddItem(item, amount, x, y) with AddItem(item, Vector2i pos)
    [HarmonyPatch(typeof(Inventory), "AddItem",
        new System.Type[] { typeof(ItemDrop.ItemData), typeof(Vector2i) })]
    static class CrateAddItemPatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item, Vector2i pos,
                           ref bool __result)
        {
            if (__instance != Plugin._crateInventory) return true;
            // Internal cache rearrange — item already belongs to this inventory, skip filter
            if (__instance.ContainsItem(item)) return true;
            if (!CrateFilter.Allow(__instance, item, pos.x, pos.y)) { __result = false; return false; }
            // 0.6.1: one-stack-per-item — mirror the ctrl+click gate so drag-drop can't sneak a 2nd stack in
            string prefab = ItemUtil.PrefabName(item);
            var existing = __instance.GetAllItems().FirstOrDefault(i => i != item && ItemUtil.PrefabName(i) == prefab);
            if (existing != null)
            {
                int room = existing.m_shared.m_maxStackSize - existing.m_stack;
                if (room <= 0)
                {
                    Player.m_localPlayer?.Message(MessageHud.MessageType.Center, "The cache already holds one stack of that.");
                    __result = false;
                    return false;
                }
                int toMove = Mathf.Min(item.m_stack, room);
                existing.m_stack += toMove;
                item.m_stack     -= toMove;
                __result = item.m_stack == 0;
                __instance.m_onChanged?.Invoke();
                return false;
            }
            return true;
        }
    }

    // Real drag-drop path (1.0): InventoryGrid.DropItem → MoveItemToThis(5-arg) → private AddItem(item,amount,x,y).
    // The Vector2i/ctrl+click overloads above never reach this private method, so the one-stack gate must live
    // here too — otherwise dragging a 2nd stack onto an empty slot creates a second stack (the 0.6.1 bug).
    [HarmonyPatch(typeof(Inventory), "AddItem",
        new System.Type[] { typeof(ItemDrop.ItemData), typeof(int), typeof(int), typeof(int), typeof(bool) })]
    static class CrateAddItemSlotPatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item, int amount, int x, int y,
                           ref bool __result)
        {
            if (__instance != Plugin._crateInventory) return true;
            if (__instance.ContainsItem(item)) return true;   // internal cache rearrange
            if (!CrateFilter.Allow(__instance, item, x, y)) { __result = false; return false; }
            string prefab = ItemUtil.PrefabName(item);
            var existing = __instance.GetAllItems().FirstOrDefault(i => i != item && ItemUtil.PrefabName(i) == prefab);
            if (existing != null)
            {
                int room = existing.m_shared.m_maxStackSize - existing.m_stack;
                if (room <= 0)
                {
                    Player.m_localPlayer?.Message(MessageHud.MessageType.Center, "The cache already holds one stack of that.");
                    __result = false;
                    return false;
                }
                int toMove = Mathf.Min(amount, room);
                existing.m_stack += toMove;
                item.m_stack     -= toMove;
                __result = toMove == amount;   // matches vanilla private-AddItem flag; MoveItemToThis drops source when m_stack==0
                __instance.m_onChanged?.Invoke();
                return false;
            }
            return true;
        }
    }

    // ctrl+click path: AddItem(item) — no position, finds a free slot
    [HarmonyPatch(typeof(Inventory), "AddItem",
        new System.Type[] { typeof(ItemDrop.ItemData) })]
    static class CrateAddItemNoPosPatch
    {
        static bool Prefix(Inventory __instance, ItemDrop.ItemData item, ref bool __result)
        {
            if (__instance != Plugin._crateInventory) return true;
            // Internal cache rearrange — item already belongs to this inventory, skip filter
            if (__instance.ContainsItem(item)) return true;
            if (!CrateFilter.Allow(__instance, item)) { __result = false; return false; }

            string prefab = ItemUtil.PrefabName(item);
            var existing = __instance.GetAllItems().FirstOrDefault(i => ItemUtil.PrefabName(i) == prefab);
            if (existing == null) return true; // no stack yet, let original place it freely

            int room = existing.m_shared.m_maxStackSize - existing.m_stack;
            if (room <= 0)
            {
                Player.m_localPlayer?.Message(MessageHud.MessageType.Center, "The cache already holds one stack of that.");
                __result = false;
                return false;
            }

            // Stack only what fits; do it manually so the original loop can't spill into a new slot
            int toMove = Mathf.Min(item.m_stack, room);
            existing.m_stack += toMove;
            item.m_stack    -= toMove;
            __result = item.m_stack == 0; // MoveItemToThis removes source only when fully moved
            __instance.m_onChanged?.Invoke();
            return false;
        }
    }

    // Pre-check swap before DropItem removes the source item from the crate
    [HarmonyPatch(typeof(InventoryGrid), "DropItem")]
    static class CrateDropItemSwapPatch
    {
        static bool Prefix(InventoryGrid __instance, Inventory fromInventory,
                           ItemDrop.ItemData item, int amount, Vector2i pos, ref bool __result)
        {
            var destInv = __instance.GetInventory();

            // Block dragging the cache item itself into the cache (would remove it from player before AddItem can reject it)
            if (destInv == Plugin._crateInventory && item.m_shared.m_name == "Pilgrim's Cache")
            {
                __result = false;
                return false;
            }

            if (fromInventory != Plugin._crateInventory) return true;

            // Internal cache rearrange — always allow, no filter needed
            if (destInv == Plugin._crateInventory) return true;

            var targetItem = destInv.GetItemAt(pos.x, pos.y);
            if (targetItem == null || targetItem == item || item.m_stack != amount) return true;

            if (!CrateFilter.Allow(fromInventory, targetItem))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Player), "ToggleEquipped")]
    static class InstantEquipWhileMovingPatch
    {
        static bool Prefix(Player __instance, ItemDrop.ItemData item, ref bool __result)
        {
            if (!Plugin.Cfg.Equipment.InstantEquipWhileMoving) return true;
            if (!item.IsEquipable()) return true;
            if (__instance.InAttack()) { __result = true; return false; }
            var t = Traverse.Create(__instance);
            bool run      = t.Field<bool>("m_run").Value;
            bool blocking = t.Field<bool>("m_blocking").Value;
            if (!run && !blocking) return true;

            if (__instance.IsItemEquiped(item))
                __instance.UnequipItem(item);
            else
                __instance.EquipItem(item);
            __result = true;
            return false;
        }
    }

    // Scale the local player's hammer reach. Place, remove, and copy-piece all gate on
    // Player.m_maxPlaceDistance (vanilla 5m), so one field covers all three. Applied each
    // frame from a captured vanilla base so it stays live-configurable and never compounds.
    [HarmonyPatch(typeof(Player), "UpdatePlacement")]
    static class HammerReachPatch
    {
        static float _baseReach = -1f;
        static void Prefix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (_baseReach < 0f) _baseReach = __instance.m_maxPlaceDistance; // capture vanilla default once
            float mult = Plugin.Cfg.Build.ReachMultiplier;
            if (mult <= 0f) mult = 1f;
            __instance.m_maxPlaceDistance = Plugin.Cfg.Build.Enabled ? _baseReach * mult : _baseReach;
        }
    }

    // Free hammer/hoe durability when a bench that could repair the tool is nearby AND covered —
    // you're close enough that the bench would do it, so the mod spares you the walk. GetPlaceDurability
    // is the single drain helper for place + remove (both tools go through it), so a Postfix zeroing
    // the result covers building/terraforming. Reuses vanilla's own range + roof checks.
    [HarmonyPatch(typeof(Player), "GetPlaceDurability")]
    static class FreeToolDurabilityPatch
    {
        static void Postfix(Player __instance, ItemDrop.ItemData tool, ref float __result)
        {
            if (!Plugin.Cfg.Build.Enabled || !Plugin.Cfg.Build.FreeToolDurabilityNearCoveredBench) return;
            if (__instance != Player.m_localPlayer) return;
            if (NearCoveredRepairBench(tool, __instance.transform.position)) __result = 0f;
        }

        // True if a repair-capable workbench is within its build range of the point (vanilla's building
        // range check) and is covered — Cover.GetCoverForPoint on its roof check point, exactly as
        // CraftingStation.CheckUsable. The player need not be under cover; the BENCH does. We target the
        // workbench directly (the bench that repairs hand tools) because the hammer is craftable with no
        // station, so deriving the station from the tool's recipe doesn't work for it.
        internal static bool NearCoveredRepairBench(ItemDrop.ItemData tool, Vector3 pos)
        {
            foreach (var st in UnityEngine.Object.FindObjectsOfType<CraftingStation>())
            {
                if (st == null || !st.m_canRepair) continue;
                if (!st.gameObject.name.StartsWith("piece_workbench")) continue;
                var p = pos; p.y = st.transform.position.y;           // build range is checked on the XZ plane
                if (Vector3.Distance(st.transform.position, p) >= st.GetStationBuildRange()) continue;
                if (st.m_craftRequireRoof)
                {
                    if (st.m_roofCheckPoint == null) continue;
                    Cover.GetCoverForPoint(st.m_roofCheckPoint.position, out _, out bool underRoof);
                    if (!underRoof) continue;
                }
                return true;
            }
            return false;
        }
    }

    // Free hammer durability on repairing structures too, under the same "near a covered bench" rule.
    // Player.Repair drains the tool directly, so snapshot durability in the Prefix and restore it.
    [HarmonyPatch(typeof(Player), "Repair")]
    static class FreeRepairDurabilityPatch
    {
        static void Prefix(ItemDrop.ItemData toolItem, out float __state) =>
            __state = toolItem?.m_durability ?? -1f;

        static void Postfix(Player __instance, ItemDrop.ItemData toolItem, float __state)
        {
            if (!Plugin.Cfg.Build.Enabled || !Plugin.Cfg.Build.FreeToolDurabilityNearCoveredBench) return;
            if (__instance != Player.m_localPlayer || toolItem == null || __state < 0f) return;
            if (toolItem.m_durability < __state &&
                FreeToolDurabilityPatch.NearCoveredRepairBench(toolItem, __instance.transform.position))
                toolItem.m_durability = __state;
        }
    }

    // ── Config classes ───────────────────────────────────────────────────────

    public class BoonsConfig
    {
        public bool   Enabled           { get; set; } = true;
        public int    XpPerKill         { get; set; } = 10;    // baseline XP for an enemy with XpHealthRef max health
        public float  XpHealthRef       { get; set; } = 40f;   // reference max-health (≈ greydwarf); XP scales with maxHP / this
        // level curve: XP to go L→L+1 = XpCurveBase × XpCurveGrowth^L. Growth>1 keeps time-per-level regular as income rises.
        public float  XpCurveBase       { get; set; } = 20f;
        public float  XpCurveGrowth     { get; set; } = 1.05f;
        public int    DrawCount         { get; set; } = 3;
        public int    Rerolls           { get; set; } = 1;
        public int    RerollCap         { get; set; } = 2;   // max boon rerolls bankable from surviving raids
        public string LevelUpVfx        { get; set; } = "fx_frozenking_aspectspawn density=6 scale=0.55 lifetime=0.7; sfx_dverger_heal_start delay=0.5; sfx_dverger_heal_finish delay=1.9";
        public float  LevelUpVfxDensity { get; set; } = 1.5f;
        public string PickSfx           { get; set; } = "sfx_frozenking_charge_whoosh";   // extra sound when a boon is picked
        public string ToggleSfx         { get; set; } = "";   // sound when opening the sheet / boon panel (find w/ pilgrim_vfx_list)
        public string ChooserCardSprite { get; set; } = "crafting_panel_bkg"; // card bg sprite (blank = native button); browse with F8
        public string ChooserPanelSprite { get; set; } = "woodpanel_settings"; // boon panel bg (blank = same as sheet)
        public float  SheetScale         { get; set; } = 1f;   // overall character-sheet scale
        public float  ChooserPanelZoom  { get; set; } = 1f;
        public string BoonAlert         { get; set; } = "ping"; // pulse|throb|bob|spin|shake|ping
        public float  XpBarWidth        { get; set; } = 10f;
        public float  XpBarNudgeX       { get; set; } = 0f;
        public float  XpBarNudgeY       { get; set; } = 0f;
        public string SheetToggleKey    { get; set; } = "Y";
        public string SheetPanelSprite  { get; set; } = "woodpanel_highres";
        public string SheetSidecarSprite { get; set; } = "woodpanel_password";   // legendaries sidecar sprite (blank = same as sheet)
        public float  SheetPanelZoom    { get; set; } = 1f;
        // --- legendaries (Unique tier) ---
        public float  LegendaryChance   { get; set; } = 0.02f;   // 0.6.1: 20%->1% (too common); 0.6.2: 1%->2% (1% too stingy, 5% too rich) — per card slot chance to roll a keystone
        public float  AttrW1            { get; set; } = 40f;     // numeric boon: relative weight to roll 1 attribute
        public float  AttrW2            { get; set; } = 30f;     // ...2 attributes
        public float  AttrW3            { get; set; } = 20f;     // ...3 attributes
        public float  AttrW4            { get; set; } = 10f;     // ...4 attributes
        // 0.6.2 roll-structure: concentrate boons by occasionally re-rolling an axis already used this boon,
        // and make individual rolls more extreme (gifts bigger, takes worse) so rolls feel influential.
        public float  RepeatAxisChance  { get; set; } = 0.30f;   // chance a later attribute re-targets an axis already rolled this boon
        public bool   BiasedMagnitude   { get; set; } = true;    // gift = better of two 0–10 rolls, take = worse (bigger) of two
        public float  PatronSetBonusK   { get; set; } = 1f;      // same-patron (Rare+) set bonus = k*n^2 to that patron's signature axis (n = count, n>=2)
        public float  RareValueThreshold  { get; set; } = 10f;   // value-score >= this → Rare (0.6.2: 6->10, rares were ~2x too common)
        public float  MagicValueThreshold { get; set; } = 5f;    // value-score >= this → Magic (was 3)
        // axis roll-weight buckets (relative; baseline = 1). Generals are rare because any general forces Rare rarity.
        public float  WeightGeneral     { get; set; } = 0.3f;    // Damage, Defense, StaminaUse, Survival
        public float  WeightResist      { get; set; } = 0.2f;    // the 8 per-type resistances (0.6.1: 0.5->0.2, were overpowered + too frequent)
        public float  WeightDmgType     { get; set; } = 0.7f;    // the 8 per-type outgoing-damage leaves
        public float  WeightStamLeaf    { get; set; } = 0.7f;    // the 8 stamina-use leaves
        public float  WeightBase        { get; set; } = 1.0f;    // everything else
        public bool   GriefEnabled      { get; set; } = true;    // "The wounds you inflict cannot be healed."
        public bool   GraceEnabled      { get; set; } = true;    // "A mortal blow leaves you at 1 HP, once per minute."
        public bool   ConvictionEnabled { get; set; } = true;    // "You cannot be staggered when blocking with a shield."
        public bool   SonderEnabled     { get; set; } = true;    // "You are granted 3x experience gained."
        public bool   DreadEnabled      { get; set; } = true;    // "You are granted sneak +30."
        public bool   AvariceEnabled    { get; set; } = true;    // "You are granted 3x treasure."
        public bool   RegretEnabled     { get; set; } = true;    // "You are granted 2x carrying weight."
        public bool   ResentEnabled     { get; set; } = true;    // "Leftover damage after you block is reflected back to the attacker."
        public bool   WrathEnabled      { get; set; } = true;    // "You deal 2x slash damage."
        public bool   BetrayalEnabled   { get; set; } = true;    // "You deal 10x backstab damage with knives."
        public bool   PanicEnabled      { get; set; } = true;    // "Drawing your bow takes 25% as long as normal."
        public bool   NostalgiaEnabled  { get; set; } = true;    // "Foods last 20% longer."
        public bool   TemerityEnabled   { get; set; } = true;    // "You deal 2x blunt damage."
        public bool   ContemptEnabled   { get; set; } = true;    // "You deal 2x pierce damage."
        public bool   PyrrhicEnabled    { get; set; } = true;    // "Grants favorable boon rolls."
        public bool   EuthanasiaEnabled { get; set; } = true;    // "Your blows slay foes below 20% health."
        public bool   UngratefulEnabled { get; set; } = true;    // "Grants +50% health regen."
        public float  PyrrhicBaseFactor { get; set; } = 0.3f;    // Pyrrhic multiplies the baseline axis weight by this (lower = stronger rolls)
    }

    public class PilgrimConfig
    {
        public TrophiesConfig   Trophies  { get; set; } = new TrophiesConfig();
        public StarredTrophyConfig StarredTrophy { get; set; } = new StarredTrophyConfig();
        public BedsConfig       Beds      { get; set; } = new BedsConfig();
        public CacheConfig      Cache     { get; set; } = new CacheConfig();
        public CartsConfig      Carts     { get; set; } = new CartsConfig();
        public ShipsConfig      Ships     { get; set; } = new ShipsConfig();
        public EquipmentConfig  Equipment { get; set; } = new EquipmentConfig();
        public BuildConfig      Build     { get; set; } = new BuildConfig();
        public RitualsConfig    Rituals   { get; set; } = new RitualsConfig();
        public BoonsConfig      Boons     { get; set; } = new BoonsConfig();

        public static PilgrimConfig Default() => new PilgrimConfig
        {
            Trophies = new TrophiesConfig { Enabled = true, Vfx = "fx_fireskeleton_nova" },
            Beds     = new BedsConfig     { SleepWithoutSpawn = true },
            Cache    = new CacheConfig    { Enabled = true, WeightContents = true },
            Carts     = new CartsConfig     { Enabled = true },
            Ships     = new ShipsConfig     { Enabled = true, NoDamageFilter = true, NoDamageRadius = 10f },
            Equipment = new EquipmentConfig { InstantEquipWhileMoving = true },
            Build     = new BuildConfig     { Enabled = true, ReachMultiplier = 4f },
            Boons     = new BoonsConfig(),
            Rituals  = new RitualsConfig
            {
                Enabled  = true,
                Cooldown = 60f,
                ComfortPeakMultiplier = 4f,
                FireMultipliers = new Dictionary<string, float>
                {
                    ["fire_pit"]      = 1.0f,
                    ["fire_pit_iron"] = 1.5f,
                    ["piece_brazier"] = 1.5f,
                    ["hearth"]        = 2.0f,
                    ["bonfire"]       = 2.5f,
                },
                Items    = new Dictionary<string, RitualItemConfig>
                {
                    ["seek_altar"]    = new RitualItemConfig { Enabled = true, Item = "BjornMeat",    HoverText = "Seek the next altar",       Message = "The wind stirs — {boss} awaits.",                                    Domain = "Navigation" },
                    ["seek_bed"]      = new RitualItemConfig { Enabled = true, Item = "Dandelion",     HoverText = "Seek your bed",              Message = "The flower carries you home...",                                            Domain = "Navigation" },
                    ["wake_home"]     = new RitualItemConfig { Enabled = true, Item = "Thistle",       HoverText = "Wake up at home",            Message = "You long for home",                 Domain = "Navigation" },
                    ["seek_trader"]   = new RitualItemConfig { Enabled = true, Item = "Coins",         HoverText = "Seek a merchant",            Message = "Gold calls to gold...",                                                     Domain = "Navigation" },
                    ["seek_dungeon"]  = new RitualItemConfig { Enabled = true, Item = "Trophy*",       HoverText = "Seek the nearest dungeon",   Message = "The veil parts — something stirs nearby.",                                 Domain = "Navigation" },
                    ["seek_player"]   = new RitualItemConfig { Enabled = true, Item = "Flint",         HoverText = "Seek a fellow pilgrim",      Message = "Find fellowship.",                                                         Domain = "Navigation" },
                    ["restore_power"] = new RitualItemConfig { Enabled = true, Item = "Mushroom*",     HoverText = "Restore your power",         Message = "The flame accepts your offering. {power} is ready.", Duration = 600f,      Domain = "Blessings" },
                    ["feather_fall"]  = new RitualItemConfig { Enabled = true, Item = "Feathers",      HoverText = "Fall without fear",          Message = "Light as a feather — fall without fear.",                                  Domain = "Blessings" },
                    ["clear_skies"]   = new RitualItemConfig { Enabled = true, Item = "GreydwarfEye",  HoverText = "Clear the skies",            Message = "The clouds part.", Duration = 900f,                                        Domain = "Blessings" },
                    ["water_walk"]    = new RitualItemConfig { Enabled = true, Item = "Stone",         HoverText = "Walk on water",              Message = "The sea grows still beneath your feet.", Duration = 60f,                   Domain = "Blessings" },
                    ["growth"]        = new RitualItemConfig { Enabled = true, Item = "AncientSeed",   HoverText = "Bless your crops",           Message = "The seed remembers the earth. Sleep, and your crops will answer.",         Domain = "Blessings" },
                    ["tame_flock"]    = new RitualItemConfig { Enabled = true, Item = "BoneFragments", HoverText = "Tame the flock",             Message = "The bones remember loyalty. Sleep, and your flock will answer.",           Domain = "Blessings" },
                    ["mead_ripen"]    = new RitualItemConfig { Enabled = true, Item = "Barley",        HoverText = "Ripen the mead",             Message = "The grain remembers the harvest. Sleep, and your mead will answer.",       Domain = "Blessings" },
                    ["kindle"]        = new RitualItemConfig { Enabled = true, Item = "Resin",         HoverText = "Kindle nearby fires",        Message = "The darkness yields.",                                                     Domain = "Blessings" },
                    ["repair"]        = new RitualItemConfig { Enabled = true, Item = "Coal",          HoverText = "Mend your works",            Message = "The fire remembers. Your works are mended.",                               Domain = "Blessings" },
                    ["giant"]         = new RitualItemConfig { Enabled = true, Item = "YmirRemains",   HoverText = "Become the mountain",        Message = "The mountain answers. You are vast.", Duration = 60f,                     Domain = "Blessings" },
                    ["bountiful"]     = new RitualItemConfig { Enabled = true, Item = "Fish*",         HoverText = "Invoke the gods' bounty",    Message = "The gods bless your bounty.", Duration = 60f, Domain = "Blessings" },
                    ["burden"]        = new RitualItemConfig { Enabled = true, Item = "RawMeat",       HoverText = "Carry great burdens",        Message = "The weight is yours to bear.", Duration = 60f, CarryBonus = 1000f,         Domain = "Blessings" },
                    ["ward_bubble"]   = new RitualItemConfig { Enabled = true, Item = "Amber",         HoverText = "Carry the shield",          Message = "A ward rises. None shall pass.", Duration = 300f,                         Domain = "Blessings" },
                    ["campfire_ward"] = new RitualItemConfig { Enabled = true, Item = "AmberPearl",    HoverText = "Raise a sanctuary",          Message = "A sanctuary rises. None shall enter.", Duration = 60f,                    Domain = "Blessings" },
                    ["clear_mist"]    = new RitualItemConfig { Enabled = true, Item = "Wisp",        HoverText = "Push the mist away",         Message = "The wisp answers. Mist retreats.", Duration = 120f,                        Domain = "Blessings" },
                    ["seek_corpse"]   = new RitualItemConfig { Enabled = true, Item = "Chitin",      HoverText = "Seek your corpse",           Message = "The bones remember. Return to what was lost.",                             Domain = "Navigation" },
                    ["tar_moat"]      = new RitualItemConfig { Enabled = false, Item = "Obsidian",     HoverText = "Raise a tar moat",           Message = "The earth bleeds black. None shall cross.",        Duration = 60f,       Domain = "Blessings" },
                    ["fire_wall"]     = new RitualItemConfig { Enabled = true, Item = "Ruby",          HoverText = "Ignite the structure",        Message = "The structure burns. None shall pass.",             Duration = 60f,       Domain = "Blessings" },
                    ["tree_stand"]    = new RitualItemConfig { Enabled = true, Item = "FirCone",       HoverText = "Raise a stand of trees",      Message = "The seeds remember the earth. Sleep, and the forest will answer.",         Domain = "Blessings" },
                    ["prime"]         = new RitualItemConfig { Enabled = true, Item = "Entrails",      HoverText = "Call to the gods",   Message = "The offering is made. The gods will answer.", MultiplierA = 0.5f, MultiplierB = 0.25f, Domain = "Blessings" },
                    ["rock_stand"]    = new RitualItemConfig { Enabled = true, Item = "WitheredBone",  HoverText = "Raise stone",                 Message = "The bones remember stone. Sleep, and the earth will answer.",              Domain = "Blessings" },
                    ["seek_deer"]        = new RitualItemConfig { Enabled = true, Item = "DeerHide",      HoverText = "Hunt the deer",        Message = "He thinks he's alone.",                    Distance = 150f, Domain = "Navigation" },
                    ["seek_boar"]        = new RitualItemConfig { Enabled = true, Item = "LeatherScraps", HoverText = "Hunt the boar",        Message = "The boar roots nearby.",                   Distance = 150f, Domain = "Navigation" },
                    ["seek_bear"]        = new RitualItemConfig { Enabled = true, Item = "BjornHide",    HoverText = "Hunt the bear",        Message = "A great shadow waits in the trees.",        Distance = 150f, Domain = "Navigation" },
                    ["seek_troll"]       = new RitualItemConfig { Enabled = true, Item = "TrollHide",     HoverText = "Hunt the troll",       Message = "The earth shudders.",                       Distance = 150f, Domain = "Navigation" },
                    ["seek_abomination"] = new RitualItemConfig { Enabled = true, Item = "Root",          HoverText = "Hunt the abomination", Message = "Something ancient stirs in the roots.",    Distance = 150f, Domain = "Navigation" },
                    ["seek_wolf"]        = new RitualItemConfig { Enabled = true, Item = "WolfPelt",      HoverText = "Hunt the wolf",        Message = "The pack circles.",                         Distance = 150f, Domain = "Navigation" },
                    ["seek_lox"]         = new RitualItemConfig { Enabled = true, Item = "LoxPelt",       HoverText = "Hunt the lox",         Message = "The plains tremble beneath it.",            Distance = 150f, Domain = "Navigation" },
                    ["seek_misthare"]    = new RitualItemConfig { Enabled = true, Item = "HareMeat",      HoverText = "Hunt the hare",        Message = "It darts through the mist.",                Distance = 150f, Domain = "Navigation" },
                    ["seek_asksvin"]     = new RitualItemConfig { Enabled = true, Item = "AskHide",      HoverText = "Hunt the asksvin",     Message = "Ash and ember — it hungers.",               Distance = 150f, Domain = "Navigation" },
                    ["seek_serpent"]     = new RitualItemConfig { Enabled = true, Item = "SerpentScale",  HoverText = "Hunt the serpent",     Message = "Something vast stirs beneath the waves.",   Distance = 150f, Domain = "Navigation" },
                    ["flaming_sword"] = new RitualItemConfig { Enabled = true, Item = "SurtlingCore",  HoverText = "Summon Dyrnwyn",             Message = "Dyrnwyn answers. Let it burn.", Duration = 60f,                           Domain = "Weapons" },
                    ["jotun_bane"]    = new RitualItemConfig { Enabled = true, Item = "Ooze",          HoverText = "Summon Jotun Bane",          Message = "Jotun Bane answers the call.", Duration = 60f,                           Domain = "Weapons" },
                    ["krom"]          = new RitualItemConfig { Enabled = true, Item = "Copper",        HoverText = "Summon Krom",                Message = "Krom rises from the deep.", Duration = 60f,                              Domain = "Weapons" },
                    ["slayer"]        = new RitualItemConfig { Enabled = true, Item = "Iron",          HoverText = "Summon Slayer",              Message = "Slayer hungers.", Duration = 60f,                                         Domain = "Weapons" },
                    ["skull_splittur"]= new RitualItemConfig { Enabled = true, Item = "Bloodbag",      HoverText = "Summon Skull Splittur",      Message = "Skull Splittur demands a reckoning.", Duration = 60f,                    Domain = "Weapons" },
                    ["himminafl"]     = new RitualItemConfig { Enabled = true, Item = "Tin",           HoverText = "Summon Himminafl",           Message = "Himminafl crackles with thunder.", Duration = 60f,                       Domain = "Weapons" },
                    ["mistwalker"]    = new RitualItemConfig { Enabled = true, Item = "Crystal",       HoverText = "Summon Mistwalker",          Message = "Mistwalker parts the veil.", Duration = 60f,                             Domain = "Weapons" },
                },
            },
        };
    }

    public class TrophiesConfig
    {
        public bool   Enabled { get; set; } = true;
        public string Vfx     { get; set; } = "fx_fireskeleton_nova";
    }

    // Starred monsters (1★ or 2★) always drop their trophy.
    public class StarredTrophyConfig
    {
        public bool Enabled { get; set; } = true;
    }

    public class CacheConfig
    {
        public bool  Enabled        { get; set; } = true;
        public bool  WeightContents { get; set; } = true;
        public float WeightScale    { get; set; } = 0.5f;
        public bool  SurvivesDeath  { get; set; } = true;
        public bool  FillStacksOnPickup { get; set; } = true;  // picked items top up an EXISTING cache stack before overflowing to inventory
    }

    public class CartsConfig
    {
        public bool Enabled { get; set; } = true;
        // Keys as UnityEngine.KeyCode names (e.g. "Q", "G", "Keypad0").
        public string ReleaseKey { get; set; } = "Q";  // instant cart grab/release
        public string BrakeKey   { get; set; } = "B";  // toggle cart handbrake
    }

    public class EquipmentConfig
    {
        public bool InstantEquipWhileMoving { get; set; } = true;
    }

    public class BuildConfig
    {
        public bool  Enabled         { get; set; } = true;
        // Scales the vanilla hammer reach (5m) for placing, removing, and copying pieces.
        public float ReachMultiplier { get; set; } = 4f;
        // When true (default), the hammer/hoe lose no durability while within build range of a
        // COVERED workbench — rewarding a proper roofed workshop. Uses vanilla's own range + roof
        // checks (CraftingStation build range + Cover.GetCoverForPoint on the roof check point).
        public bool  FreeToolDurabilityNearCoveredBench { get; set; } = true;
    }

    public class BedsConfig
    {
        public bool SleepWithoutSpawn { get; set; } = true;
    }

    public class ShipsConfig
    {
        public bool  Enabled        { get; set; } = true;
        public bool  NoDamageFilter { get; set; } = true;
        public float NoDamageRadius { get; set; } = 30f;

        // Deck fire pit — a real fire_pit_iron the player mounts by interacting with the mast
        // (costs one fire_pit_iron item, refunded on removal). Longship + Ashlands drakkar only.
        // FirePit* = the fire's LOCAL position on the hull (default ~2m BEHIND the mast). Mast* =
        // the local position of the invisible interact volume around the mast. Tune via YAML + relaunch.
        public bool  FirePit        { get; set; } = true;
        public float FirePitX       { get; set; } = 0f;
        public float FirePitY       { get; set; } = 0.5f;
        public float FirePitZ       { get; set; } = -2f;
        public float MastX          { get; set; } = 0f;
        public float MastY          { get; set; } = 1.5f;
        public float MastZ          { get; set; } = 0f;

        // Drakkar (Ashlands longship) has a higher deck than the vikingship, so it gets its own
        // fire-pit offset.
        public float DrakkarFirePitX { get; set; } = 0f;
        public float DrakkarFirePitY { get; set; } = 1.9f;
        public float DrakkarFirePitZ { get; set; } = -3.5f;

        // Karve resin torch — resource-based (no carryable item). The cost is refunded on removal.
        // Piece/costs are config so a wrong prefab name can be fixed in YAML without a rebuild.
        public bool   KarveTorch      { get; set; } = true;
        public string KarveTorchPiece { get; set; } = "piece_groundtorch_wood";
        public int    TorchWood       { get; set; } = 1;
        public int    TorchResin      { get; set; } = 1;
        public float  TorchX          { get; set; } = 0f;
        public float  TorchY          { get; set; } = 0.5f;
        public float  TorchZ          { get; set; } = -1.5f;
        public float  KarveMastX      { get; set; } = 0f;
        public float  KarveMastY      { get; set; } = 1.2f;
        public float  KarveMastZ      { get; set; } = 0f;
    }

    public class RitualsConfig
    {
        public bool   Enabled   { get; set; } = true;
        public float  Cooldown  { get; set; } = 60f;
        public bool   ShowHints { get; set; } = true;
        // When true, the item↔effect mapping is randomized per-world (organic ritual discovery).
        // Default off until the feature is proven; see pilgrim_shuffle_ritual_map / pilgrim_show_ritual_map.
        public bool   RandomizeMapping { get; set; } = false;
        // When true (default), simply holding a ritual ingredient (re)teaches you its ritual — on
        // spawn AND immediately after a reshuffle. So a reshuffle only truly forgets rituals whose
        // ingredient you aren't carrying. Set false for hardcore rediscovery: a reshuffle sticks and
        // you must re-encounter the ingredient (world pickup, trader buy, chest pull) to relearn.
        public bool   AutoRelearn { get; set; } = true;
        public float  ComfortPeakMultiplier { get; set; } = 4f;
        // Keys as UnityEngine.KeyCode names.
        public string RelinquishKey { get; set; } = "Z";  // hold to relinquish all active rituals
        public string HintToggleKey { get; set; } = "H";  // toggle offering hints at a campfire
        public string HintPageKey   { get; set; } = "R";  // cycle hint page
        public Dictionary<string, float> FireMultipliers { get; set; } = new Dictionary<string, float>
        {
            ["fire_pit"]      = 1.0f,
            ["fire_pit_iron"] = 1.5f,
            ["piece_brazier"] = 1.5f,
            ["hearth"]        = 2.0f,
            ["bonfire"]       = 2.5f,
        };
        public Dictionary<string, RitualItemConfig> Items { get; set; } = new Dictionary<string, RitualItemConfig>();
    }

    public class RitualItemConfig
    {
        public bool   Enabled   { get; set; } = true;
        public string Item      { get; set; } = "";
        public string HoverText { get; set; } = "";
        public string Message   { get; set; } = "";
        public float  Duration   { get; set; } = 0f;
        public float  Distance   { get; set; } = 0f;
        public float  CarryBonus  { get; set; } = 0f;
        public float  MultiplierA { get; set; } = 2f;
        public float  MultiplierB { get; set; } = 2f;
        public string Domain      { get; set; } = "Blessings";
    }
}
