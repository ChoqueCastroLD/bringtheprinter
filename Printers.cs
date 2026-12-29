using System.Collections;
using Bolt;
using HarmonyLib;
using RedLoader;
using RedLoader.Utils;
using Sons.Crafting.Structures;
using Sons.Electricity;
using Sons.Gameplay;
using Sons.Input;
using Sons.Items.Core;
using Sons.Weapon;
using SonsSdk;
using SonsSdk.Networking;
using TheForest.Utils;
using UdpKit;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BringThePrinter;

public static class Printers
{
    public const int PartsId = 7390;
    public const int LaptopId = 7391;
    public const int PrinterEntity = 7390741, LaptopEntity = 7390742, PrinterDevice = 7390743, LaptopDevice = 7390744, PartsPickup = 7390745, LaptopPickup = 7390746;
    const float Reach = 2.5f;
    const float RespawnDistance = 60f;
    const float BreakAmount = 36f;
    const float PulseLength = 1.5f;
    static readonly Dictionary<string, string> Sounds = new()
    {
        ["PrinterOn"] = "event:/SotF Events/player sounds/ElectricGrid/Electrical_Pulse",
        ["LaptopOn"] = "event:/SotF Events/player sounds/ElectricGrid/Electric_LightSwitch",
        ["PrinterOff"] = "event:/endgame/sfx_endgame/button_click_off",
        ["LaptopOff"] = "event:/endgame/sfx_endgame/button_click_off",
        ["PrinterHit"] = "event:/player/actions/impacts/metal_plane_impact",
        ["LaptopHit"] = "event:/physics/metal/metal_impact",
        ["PrinterBreak"] = "event:/SotF Events/InGame Sequences/Gold Room/Goldroom_2056_LaptopSmash",
        ["LaptopBreak"] = "event:/physics/Devices/break_laptop",
        ["Sparks"] = "event:/SotF Events/Ambient/Spark",
    };
    static readonly Vector3 PartsSlot = new(-2.45f, 0, 1.75f), LaptopSlot = new(-2.45f, 0, 2.3f);

    public class Placed
    {
        public int Recipe = Blueprint.PrinterRecipeId;
        public float X, Y, Z, Yaw, Resin, Time;
        public bool Printing, Done;
        public int Job;
    }

    public class Drop
    {
        public int Id;
        public float X, Y, Z;
    }

    public class Data
    {
        public List<Placed> Printers = new();
        public List<Drop> Drops = new();
        public List<Blueprint.Pending> Blueprints = new();
    }

    public class Station
    {
        public Resin3dPrinter Printer;
        public Resin3dPrinterLaptop Laptop;
    }

    public class Built
    {
        public ElectricDeviceScrewStructure Structure;
        public PowerFlowIndicator Power;
        public Resin3dPrinter Printer;
        public Resin3dPrinterLaptop Laptop;
        public Placed Placed;
        public bool? On, Held;
        public bool Jammed;
        public List<Built> Linked = new();
        // The structure's parent when Follow last looked (-1: not yet).
        public IntPtr Parent = new(-1);
        public Component Device => Printer ? Printer : Laptop;
        public bool IsPrinter => Placed.Recipe == Blueprint.PrinterRecipeId;
        public bool Powered => Power._hasPower && !Power._isOverloaded;
        public Wire Wire => Structure.GetComponent<Wire>();
    }

    // A SonsSdk packet is one raw UDP datagram: never sent again when lost, and dropped whole above 2400 bytes. So the
    // station list goes out in numbered parts with a version, the hello is retried until a whole version arrived, and
    // every change is sent twice.
    public class Sync : Packets.NetEvent
    {
        // Stations are identified by the printer position: on clients the bunker printers are network copies that
        // all share one SerializedName, so their list order does not match the server's.
        // (3: the state is sent in parts)
        public override string Id => "BringThePrinter_Stations3";

        // 40 stations x 20 bytes = 800 bytes per part.
        const int PerPart = 40, Retries = 5;
        const float RetryAfter = 2, Again = 0.3f;

        // kind: 0 = send me the state, 1 = break printer, 2 = take laptop
        public void Request(Vector3 printer, int kind)
        {
            var p = NewPacket(16, GlobalTargets.OnlyServer);
            WriteVector(p.Packet, printer);
            p.Packet.WriteInt(kind);
            Send(p);
        }

        // ---- host ----

        int _version;

        public void Broadcast(List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> state)
        {
            var version = ++_version;
            SendParts(state, version, null);
            Later(state, version).RunCoro();
        }

        IEnumerator Later(List<(Vector3, bool, bool)> state, int version)
        {
            yield return new WaitForSeconds(Again);
            if (BoltNetwork.isServer && version == _version) SendParts(state, version, null);
        }

        public void Answer(List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> state, BoltConnection to) => SendParts(state, _version, to);

        // A handful of stations in practice; every part fits well under the limit, and a few go out in one frame safely.
        void SendParts(List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> state, int version, BoltConnection to)
        {
            var parts = Mathf.Max(1, (state.Count + PerPart - 1) / PerPart);
            for (var part = 0; part < parts; part++)
            {
                var from = part * PerPart;
                var n = Mathf.Min(PerPart, state.Count - from);
                var size = 10 + n * 20;
                var p = to != null ? NewPacket(size, to) : NewPacket(size, GlobalTargets.Everyone);
                p.Packet.WriteInt(version);
                p.Packet.WriteUShort((ushort)part);
                p.Packet.WriteUShort((ushort)parts);
                p.Packet.WriteUShort((ushort)n);
                for (var i = from; i < from + n; i++)
                {
                    WriteVector(p.Packet, state[i].Printer);
                    p.Packet.WriteBool(state[i].PrinterOn);
                    p.Packet.WriteBool(state[i].LaptopOn);
                }
                Send(p);
            }
        }

        // ---- client ----

        int _have = -1, _building = -1, _asks;
        List<(Vector3, bool, bool)>[] _parts;
        bool _asking;

        // On joining: ask for the state, and again every couple of seconds (a few times) until a whole version is in.
        public void Hello()
        {
            if (!BoltNetwork.isClient) return;
            _have = _building = -1;
            _parts = null;
            _asks = 0;
            Ask();
            if (!_asking) Retry().RunCoro();
        }

        void Ask()
        {
            _asks++;
            Request(Vector3.zero, 0);
        }

        IEnumerator Retry()
        {
            _asking = true;
            while (BoltNetwork.isClient && _asks < Retries)
            {
                yield return new WaitForSeconds(RetryAfter);
                if (_have >= 0 || !BoltNetwork.isClient) break;
                RLog.Msg("Bring the Printer: no station state from the host yet, asking again");
                Ask();
            }
            _asking = false;
        }

        void ReadPart(UdpPacket packet)
        {
            var version = packet.ReadInt();
            var part = packet.ReadUShort();
            var parts = packet.ReadUShort();
            var n = packet.ReadUShort();
            // A repeat of the version already applied, or an older one, changes nothing.
            if (version <= _have || version < _building || part >= parts) return;
            if (version > _building)
            {
                _building = version;
                _parts = new List<(Vector3, bool, bool)>[parts];
            }
            if (part >= _parts.Length) return;
            var list = new List<(Vector3, bool, bool)>();
            for (var i = 0; i < n; i++) list.Add((ReadVector(packet), packet.ReadBool(), packet.ReadBool()));
            _parts[part] = list;
            if (_parts.Any(x => x == null)) return;
            var state = _parts.SelectMany(x => x).ToList();
            _have = version;
            _parts = null;
            Apply(state);
        }

        static void WriteVector(UdpPacket p, Vector3 v)
        {
            p.WriteFloat(v.x);
            p.WriteFloat(v.y);
            p.WriteFloat(v.z);
        }

        static Vector3 ReadVector(UdpPacket p) => new(p.ReadFloat(), p.ReadFloat(), p.ReadFloat());

        public override void Read(UdpPacket packet, BoltConnection fromConnection)
        {
            if (BoltNetwork.isServer)
            {
                var at = ReadVector(packet);
                var kind = packet.ReadInt();
                if (kind == 0 && fromConnection != null) Answer(CurrentState(), fromConnection);
                else Requested(at, kind);
                return;
            }
            ReadPart(packet);
        }
    }

    // Absolute: the laptop and the printer it should now use, so a lost or repeated message can't shift the choice.
    public class Switch : Packets.NetEvent
    {
        // (3: names the laptop and the printer by their network ids, not by where they stand: on a moving raft the
        // host and a client don't see them at quite the same spot)
        public override string Id => "BringThePrinter_Switch3";

        public void Request(Built laptop, Built printer)
        {
            var (l, p) = (IdOf(laptop), IdOf(printer));
            if (l == 0 || p == 0) return;
            Send(l, p);
            Again(l, p).RunCoro();
        }

        // Sent twice (now and a moment later): choosing the same printer again changes nothing.
        IEnumerator Again(ulong laptop, ulong printer)
        {
            yield return new WaitForSeconds(0.3f);
            if (BoltNetwork.isClient) Send(laptop, printer);
        }

        void Send(ulong laptop, ulong printer)
        {
            var p = NewPacket(16, GlobalTargets.OnlyServer);
            p.Packet.WriteULong(laptop);
            p.Packet.WriteULong(printer);
            Send(p);
        }

        public override void Read(UdpPacket packet, BoltConnection fromConnection)
        {
            var (l, p) = (packet.ReadULong(), packet.ReadULong());
            if (!BoltNetwork.isServer) return;
            var laptop = Rebuilt.FirstOrDefault(b => b.Laptop && IdOf(b) == l);
            var printer = laptop?.Linked.FirstOrDefault(b => IdOf(b) == p);
            if (printer != null) Select(laptop, printer);
        }
    }

    // The network id of a built printer or laptop: its structure's entity (0 when it has none).
    static ulong IdOf(Built b) => b?.Structure && b.Structure.GetComponent<BoltEntity>() is { } e && e.isAttached ? e.networkId.PackedValue : 0;

    public static Sync Net { get; } = new();
    public static Switch Switcher { get; } = new();
    public static Data State { get; private set; } = new();
    public static List<Station> Stations { get; } = new();
    public static List<Built> Rebuilt { get; } = new();
    public static List<(int Id, GameObject Go)> Drops { get; } = new();
    static readonly List<Il2CppSystem.Object> Pinned = new();
    static readonly Dictionary<IntPtr, List<Component>> Hidden = new();
    static Station _template;
    static GameObject _printerPrefab, _laptopPrefab;
    static Transform _holder;
    static float _nextTick, _nextScan;
    // Printers and laptops seen by the Start/Attached hooks. Scanning the scene instead costs ~150 ms with the game's
    // ~2M objects, so it only happens once, in Activate.
    static readonly List<Resin3dPrinter> KnownPrinters = new();
    static readonly List<Resin3dPrinterLaptop> KnownLaptops = new();
    static bool _dirty, _near;
    static string _sent;
    static bool _models;
    static List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> _remote;
    static Component _grabbed;
    static Built _shown;

    public static Transform Holder
    {
        get
        {
            if (_holder) return _holder;
            var go = new GameObject("BringThePrinterPrefabs");
            go.SetActive(false);
            return _holder = go.DontDestroyOnLoad().HideAndDontSave().transform;
        }
    }

    public static void Clear()
    {
        State = new Data();
        Stations.Clear();
        Rebuilt.Clear();
        Fresh.Clear();
        Drops.Clear();
        Hidden.Clear();
        KnownPrinters.Clear();
        KnownLaptops.Clear();
        _template = null;
        _blueprintsAt = -1;
        _blueprintsOk = _restoreLater = false;
        _sent = null;
        _remote = null;
        _models = false;
        _spawned = false;
    }

    public static Data Save()
    {
        Prune();
        // Where each one stands now: a raft carries them away from where they were built.
        foreach (var b in Rebuilt.Where(b => b.Structure)) Where(b.Placed, b.Structure.transform);
        foreach (var b in Rebuilt.Where(b => b.Printer)) Store(b);
        Drops.RemoveAll(d => !d.Go || !d.Go.activeInHierarchy);
        if (!_restoreLater) State.Blueprints = Blueprint.Save();
        State.Drops = Drops.Select(d => new Drop { Id = d.Id, X = d.Go.transform.position.x, Y = d.Go.transform.position.y, Z = d.Go.transform.position.z }).ToList();
        // The SDK also writes mod data into each player's own save: a client's view of the host's world must not travel.
        return BoltNetwork.isClient ? new Data() : State;
    }

    static void Where(Placed p, Transform t) => (p.X, p.Y, p.Z, p.Yaw) = (t.position.x, t.position.y, t.position.z, t.eulerAngles.y);

    // How far a saved printer may be from the structure the game put back (a raft rocks a little while the world loads).
    const float Match = 0.3f;

    static float Distance(Placed p, Transform t) => Vector3.Distance(new Vector3(p.X, p.Y, p.Z), t.position);

    static void Store(Built b)
    {
        var (p, printer) = (b.Placed, b.Printer);
        (p.Resin, p.Time, p.Printing, p.Done, p.Job) = (printer.CurrentResinVolume, printer._timeInCurrentPrintJob, printer.IsPrinting, printer.HasCompletedPrintsOnTheBed, printer._printedItemBlueprint ? printer._printedItemBlueprint.Id : -1);
    }

    static void Restore(Built b)
    {
        var (p, printer) = (b.Placed, b.Printer);
        printer._currentResinVolume = p.Resin;
        var job = p.Printing || p.Done ? Job(p.Job) : null;
        if (job)
        {
            printer.LoadBlueprint(job);
            printer.StartPrint(p.Done ? job.TotalPrintTime : p.Time);
        }
        if (BoltNetwork.isServer) printer.RefillResin(0, true);
    }

    // The game's print blueprints, looked up by id (one search for all of them, not one per printer).
    static readonly Dictionary<int, PrintedItemBlueprint> Jobs = new();

    static PrintedItemBlueprint Job(int id)
    {
        if (Jobs.TryGetValue(id, out var job) && job) return job;
        Jobs.Clear();
        foreach (var b in Resources.FindObjectsOfTypeAll<PrintedItemBlueprint>())
            if (b) Jobs[b.Id] = b;
        return Jobs.TryGetValue(id, out job) ? job : null;
    }

    public static void Load(Data data)
    {
        // A joining client may read its own player save: the world (and its blueprints) is the host's.
        if (BoltNetwork.isClient) data = null;
        State = data ?? new Data();
        State.Printers ??= new();
        State.Drops ??= new();
        State.Blueprints ??= new();
        if (_template != null && !BoltNetwork.isClient) SpawnAll();
    }

    public static void Activate()
    {
        if (_template != null) return;
        Remember(Resources.FindObjectsOfTypeAll<Resin3dPrinter>().Where(p => p && p.gameObject.scene.IsValid()));
        var bunker = Bunker();
        // A joining client gets built printers and blueprints from the host while it is still loading, before the bunkers
        // exist. Bolt drops the connection if our prefabs aren't registered by then, so build them from the game's own
        // printer prefabs. RefreshStations picks up the bunker stations once they load.
        var template = bunker.Count > 0 ? bunker[0] : BoltNetwork.isClient ? PrefabTemplate() : null;
        if (template == null) return;
        // (asked again a moment later by Tick while it is not)
        if (!Blueprint.Ready()) { _retryAt = Time.time + 2; return; }

        Stations.Clear();
        Stations.AddRange(bunker);
        _template = template;
        _printerPrefab ??= Device(_template.Printer, PrinterDevice, BoltFactories.Resin3dPrinterState);
        _laptopPrefab ??= Device(_template.Laptop, LaptopDevice, BoltFactories.Resin3dPrinterLaptopState);
        RegisterItems();
        Pickup(PartsId, PartsPickup, _template.Printer.transform, 0.5f);
        Pickup(LaptopId, LaptopPickup, _template.Laptop.transform, 1f);
        foreach (var s in Stations) Setup(s);
        _blueprintTries = 0;
        Blueprints();
    }

    // The blueprints are made from the SDK's crafting-node template. On a few PCs (crash reports SML-RUFT-D2G2,
    // SML-A7FX-2W49: other mods' blueprints failed the same way there) it was missing when the world loaded and the
    // registration threw: the printer could not be built all session, and the bunker printers were never set up either.
    // Now the printers come up first, and the blueprints are tried again every 2 seconds (15 times at most).
    static float _blueprintsAt = -1;
    static int _blueprintTries;
    // (Saved blueprints and missing printers are made from the blueprints: until those are in, they wait, and a save
    // in the meantime keeps the saved blueprints as they were.)
    static bool _blueprintsOk, _restoreLater;

    static void Blueprints()
    {
        _blueprintsAt = -1;
        string why;
        try
        {
            if (Blueprint.Register(_printerPrefab.transform, _laptopPrefab.transform))
            {
                RLog.Msg(_blueprintTries == 0 ? "Bring the Printer blueprints registered" : $"Bring the Printer blueprints registered (try {_blueprintTries + 1})");
                _blueprintsOk = true;
                if (_restoreLater)
                {
                    _restoreLater = false;
                    RestoreAll();
                }
                return;
            }
            why = "the blueprint template is not there yet";
        }
        catch (Exception e)
        {
            why = e.Message.Split('\n')[0].Trim();
            Blueprint.DropLeftovers();
        }
        if (++_blueprintTries >= 15)
        {
            RLog.Error("[BringThePrinter] the 3D printer blueprints could not be registered this session: " + why);
            return;
        }
        if (_blueprintTries == 1) RLog.Warning("[BringThePrinter] 3D printer blueprints not registered yet (" + why + "), trying again in 2 s");
        _blueprintsAt = Time.time + 2;
    }

    static void Remember(IEnumerable<Resin3dPrinter> printers)
    {
        foreach (var p in printers)
            if (KnownPrinters.All(k => k.Pointer != p.Pointer)) KnownPrinters.Add(p);
    }

    static void Seen(Resin3dPrinter printer)
    {
        if (!printer || !printer.gameObject.scene.IsValid()) return;
        Remember(new[] { printer });
        _dirty = true;
    }

    static void Seen(Resin3dPrinterLaptop laptop)
    {
        if (!laptop || !laptop.gameObject.scene.IsValid()) return;
        if (KnownLaptops.All(k => k.Pointer != laptop.Pointer)) KnownLaptops.Add(laptop);
        _dirty = true;
    }

    // Rebuilt printers are copies of a bunker one and keep its SerializedName: once wired to a laptop they look like a
    // bunker station, and breaking them would hand out free parts every time they came back.
    static bool IsRebuilt(Resin3dPrinter p) => (p._printerName?.StartsWith("BringThePrinter_") ?? false) || Rebuilt.Any(b => b.Printer && b.Printer.Pointer == p.Pointer);

    static List<Station> Bunker() => KnownPrinters
        .Where(p => p && p.gameObject.scene.IsValid() && p._connectedLaptop && p.SerializedName.StartsWith("Resin3dPrinter_") && !IsRebuilt(p))
        .Select(p => new Station { Printer = p, Laptop = p._connectedLaptop }).ToList();

    // The networked printer and laptop prefabs the bunker ones are spawned from.
    static Station PrefabTemplate()
    {
        var printer = Resources.FindObjectsOfTypeAll<Resin3dPrinter>().FirstOrDefault(p => p && !p.gameObject.scene.IsValid() && p.GetComponent<BoltEntity>());
        var laptop = Resources.FindObjectsOfTypeAll<Resin3dPrinterLaptop>().FirstOrDefault(l => l && !l.gameObject.scene.IsValid() && l.GetComponent<BoltEntity>());
        if (!printer || !laptop) RLog.Warning("[BringThePrinter] printer prefabs not loaded yet");
        return printer && laptop ? new Station { Printer = printer, Laptop = laptop } : null;
    }

    // Clients get the bunker printers as network copies, maybe after Activate: pick up new ones, drop destroyed ones.
    static void RefreshStations()
    {
        var gone = Stations.RemoveAll(s => !s.Printer || !s.Laptop || IsRebuilt(s.Printer));
        if (!_dirty)
        {
            if (gone > 0) _sent = null;
            return;
        }
        _dirty = false;
        KnownPrinters.RemoveAll(p => !p);
        KnownLaptops.RemoveAll(l => !l);
        var added = 0;
        foreach (var s in Bunker().Where(b => Stations.All(s => s.Printer.Pointer != b.Printer.Pointer)))
        {
            Stations.Add(s);
            Setup(s);
            added++;
        }
        if (added > 0 && _remote != null) Apply(_remote);
        if (gone + added > 0) _sent = null;
    }

    static Station StationAt(Vector3 printer) => Stations.Where(s => s.Printer && s.Laptop)
        .OrderBy(s => Vector3.Distance(s.Printer.transform.position, printer)).FirstOrDefault(s => Vector3.Distance(s.Printer.transform.position, printer) < 1f);

    public static void Init()
    {
        Activate();
        if (_template == null)
        {
            if (_retryAt > 0) return; // waiting for the blueprint system, not for the bunker
            RLog.Error("No bunker 3D printers found");
            return;
        }

        if (BoltNetwork.isClient) Net.Hello();
        else if (!_spawned) SpawnAll(); // Load may have done it already
        Models();
    }

    // On clients the bunker printers found by Activate can be destroyed and replaced by network copies: use a live one.
    static void Models()
    {
        if (_models) return;
        var source = Stations.FirstOrDefault(s => s.Printer && s.Laptop) ?? Bunker().FirstOrDefault();
        if (source == null) return;
        AddInventoryModel(PartsId, source.Printer.transform, 0.25f, PartsSlot);
        AddInventoryModel(LaptopId, source.Laptop.transform, 0.5f, LaptopSlot);
        ItemTools.GetInventoryLayoutItemGroup(LaptopId).transform.localRotation = Quaternion.Euler(0, 180, 0);
        _models = true;
    }

    static Texture2D Texture(string name)
    {
        var texture = AssetLoaders.LoadTextureFromAssembly(typeof(Printers).Assembly, $"Resources.{name}.png");
        texture.hideFlags = HideFlags.HideAndDontSave;
        return texture;
    }

    public static void Network(GameObject go, int id, string serializer = null)
    {
        var entity = go.GetComponent<BoltEntity>() ?? go.AddComponent<BoltEntity>();
        entity._prefabId = id;
        entity._sceneGuid = string.Empty;
        if (serializer != null)
        {
            entity._serializerGuid = serializer;
            entity._queryOptionIEntityBehaviour = QueryOptions.GetComponentsInChildren;
        }
        EntityManager.RegisterPrefab(entity);
    }

    static GameObject Device(Component source, int id, string serializer)
    {
        var t = Object.Instantiate(source.gameObject, Holder).transform;
        t.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
        t.gameObject.SetActive(true);
        Network(t.gameObject, id, serializer);
        return t.gameObject;
    }

    public static void RegisterItems()
    {
        RegisterItem(PartsId, "3D Printer Parts", "Parts of a broken 3D printer. Rebuild it from the blueprint book and power it with a solar panel.", "PrinterIcon");
        RegisterItem(LaptopId, "Printer Laptop", "The laptop that runs a 3D printer. Place it from the blueprint book and wire it to a powered printer.", "LaptopIcon");
    }

    static void RegisterItem(int id, string name, string description, string iconName)
    {
        if (!ItemDatabaseManager._instance || ItemTools.IsItemRegistered(id)) return;
        var icon = Texture(iconName);
        var data = ItemTools.CreateAndRegisterItem(id, name, 10, icon, description);
        data._uiData._outlineIcon = icon;
        data._uiData._titlePlural = name;
        data._type &= ~Sons.Items.Core.Types.CraftingMaterial;
    }

    static void Pickup(int id, int entity, Transform source, float scale)
    {
        var name = ItemDatabaseManager.ItemById(id)._name;
        LocalizationTools.ItemsTable.AddEntry($"I_{id}_PLURAL", name);
        var pickup = ItemTools.GetPickupPrefab(id);
        if (pickup && pickup.name == name + "Pickup") return;
        var layer = ItemTools.GetPickupPrefab(ItemTools.Identifiers.DeerHide).GetComponent<Sons.Gameplay.PickUp>()._itemRenderable.gameObject.layer;
        var model = Model(source, layer);
        model.transform.localScale = Vector3.one * scale;
        new ItemTools.ItemBuilder(model, ItemDatabaseManager.ItemById(id)).SetupPickup(model);
        Object.Destroy(model);
        pickup = ItemTools.GetPickupPrefab(id);
        pickup.name = name + "Pickup";
        pickup.SetParent(Holder, false);
        pickup.gameObject.SetActive(true);
        Network(pickup.gameObject, entity);
    }

    static void AddInventoryModel(int id, Transform source, float scale, Vector3 position)
    {
        if (ItemTools.GetInventoryLayoutItemGroup(id)) return;
        var model = Model(source, LayerMask.NameToLayer("Inventory"));
        foreach (var r in model.GetComponentsInChildren<MeshRenderer>()) r.gameObject.AddComponent<BoxCollider>();
        model.transform.localScale = Vector3.one * scale;
        new ItemTools.ItemBuilder(model, ItemDatabaseManager.ItemById(id)).AddInventoryItem(position);
        Object.Destroy(model);
        // (The SDK's stand-in for the game's component is made without telling the memory keeper what it refers to: whatever
        // isn't held here is thrown away, and the next clean-up on the way to the title screen could end the game.)
        foreach (var r in ItemTools.GetInventoryLayoutItemGroup(id).GetComponentsInChildren<Endnight.Rendering.AssetReferenceRenderable>(true))
        {
            Pinned.Add(r._addedMeshColliders = new Il2CppSystem.Collections.Generic.List<MeshCollider>());
            Pinned.Add(r._swappedMaterialsCache = new Il2CppSystem.Collections.Generic.Dictionary<Material, Material>());
            Pinned.Add(r.__onRenderableLoaded_k__BackingField = new UnityEngine.Events.UnityEvent<Transform>());
            Pinned.Add(r.__onRenderableUnloaded_k__BackingField = new UnityEngine.Events.UnityEvent());
        }
    }

    public static GameObject Model(Transform source, int layer)
    {
        var model = new GameObject(source.name + "Model");
        var meshes = new HashSet<string>();
        foreach (var filter in source.GetComponentsInChildren<MeshFilter>(true))
        {
            var renderer = filter.GetComponent<MeshRenderer>();
            if (!renderer || !filter.sharedMesh || filter.sharedMesh.name.Contains("Broken") || !meshes.Add(filter.sharedMesh.name)) continue;
            var part = new GameObject(filter.name) { layer = layer };
            part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
            part.AddComponent<MeshRenderer>().sharedMaterials = renderer.sharedMaterials;
            var t = part.transform;
            t.SetParent(model.transform, false);
            t.SetLocalPositionAndRotation(source.InverseTransformPoint(filter.transform.position), Quaternion.Inverse(source.rotation) * filter.transform.rotation);
            t.localScale = filter.transform.lossyScale;
        }
        return model;
    }

    public static Bounds LocalBounds(Transform root)
    {
        var bounds = new Bounds();
        var any = false;
        foreach (var f in root.GetComponentsInChildren<MeshFilter>(true).Where(f => f.sharedMesh && !f.sharedMesh.name.Contains("Broken") && f.GetComponent<MeshRenderer>()))
        {
            var m = f.sharedMesh.bounds;
            for (var i = 0; i < 8; i++)
            {
                var p = root.InverseTransformPoint(f.transform.TransformPoint(m.center + Vector3.Scale(m.extents, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1))));
                if (any) bounds.Encapsulate(p);
                else bounds = new Bounds(p, Vector3.zero);
                any = true;
            }
        }
        return bounds;
    }

    static GameObject Spawn(GameObject prefab, Vector3 position, Quaternion rotation)
    {
        var go = BoltNetwork.isRunning ? BoltNetwork.Instantiate(prefab, position, rotation).gameObject : Object.Instantiate(prefab, position, rotation);
        go.SetActive(true);
        return go;
    }

    static void Destroy(GameObject go)
    {
        var entity = go.GetComponent<BoltEntity>();
        if (entity && entity.isAttached) BoltNetwork.Destroy(go);
        else Object.Destroy(go);
    }

    static void Setup(Station s)
    {
        Breakable(s.Printer, BreakAmount, () => Broken(s, false));
        Breakable(s.Laptop, 1f, () => Broken(s, true));
    }

    static void Breakable(Component target, float amount, Action onBreak)
    {
        var collider = target.GetComponentsInChildren<Collider>(true).First(c => !c.isTrigger);
        var node = collider.GetComponent<DamageNode>() ?? collider.gameObject.AddComponent<DamageNode>();
        node._collider = collider;
        node._autoFindCollider = false;
        node.SetUseBreak(true);
        node.SetBreakAmount(amount);
        node.RepairBreak();
        node.RegisterImpactCallback((Action<IImpactSender, IImpactData>)((_, _) => Hit(target is Resin3dPrinter, collider)));
        node.RegisterBreakCallback((Action<IBreakSender, IImpactData>)((_, _) => onBreak()));
    }

    static Built Of(Component c) => Rebuilt.FirstOrDefault(b => b.Structure && b.Structure.gameObject == c.gameObject);

    public static DamageNode Node(Component target) => target.GetComponentInChildren<DamageNode>(true);

    static void Sound(string name, Vector3 position)
    {
        if (!FMOD_StudioSystem.TryGetInstance(out var fmod, false)) return;
        var sound = fmod.PlayOneShot(Sounds[name], position, null);
        if (name == "PrinterOn") Stop(sound).RunCoro();
    }

    static IEnumerator Stop(FMOD.Studio.EventInstance sound)
    {
        yield return new WaitForSeconds(PulseLength);
        sound.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
    }

    static void Sound(Component device, string action, Vector3 position) => Sound((device is Resin3dPrinter ? "Printer" : "Laptop") + action, position);

    static void Hit(bool printer, Collider collider)
    {
        if (!LocalPlayer.MainCamTr) return;
        var eye = LocalPlayer.MainCamTr.position;
        var point = collider.ClosestPoint(eye);
        Sound(printer ? "PrinterHit" : "LaptopHit", point);
        if (!printer) return;
        Sound("Sparks", point);
        ImpactEffectManager.SpawnSurfaceImpactObject(ImpactEffectManager.ParticleType.Sparks, point, Quaternion.LookRotation(eye - point), Vector3.zero, false);
    }

    static bool _spawned;

    static void SpawnAll()
    {
        _spawned = true;
        foreach (var d in Drops.Where(d => d.Go)) Destroy(d.Go);
        Drops.Clear();
        foreach (var d in State.Drops) SpawnPickup(d.Id, new Vector3(d.X, d.Y, d.Z));
        if (!_blueprintsOk)
        {
            _restoreLater = true;
            return;
        }
        RestoreAll();
    }

    static void RestoreAll()
    {
        Blueprint.Restore(State.Blueprints);
        RestoreBuilt().RunCoro();
    }

    static IEnumerator RestoreBuilt()
    {
        yield return null;
        if (State.Printers.Count == 0) yield break; // nothing to put back: skip the scene search
        var free = Object.FindObjectsOfType<ElectricDeviceScrewStructure>().Where(s => Blueprint.IsOurs(s._recipe)).ToList();
        var missing = new List<Placed>();
        // The ones from this save only (Track may have added new ones for structures it couldn't place yet).
        foreach (var p in State.Printers.Where(p => !Fresh.Contains(p)).ToList())
        {
            var s = free.Where(s => s._recipe._id == p.Recipe && Distance(p, s.transform) < Match).OrderBy(s => Distance(p, s.transform)).FirstOrDefault();
            if (s) free.Remove(s);
            else missing.Add(p);
        }
        var made = 0;
        foreach (var p in missing)
        {
            // Not where it was written down: a raft carried it off (saves before 1.4.15 kept where it was built). The
            // game put it back on the raft, so it isn't lost: that structure gets this printer's state.
            var s = free.Where(s => s._recipe._id == p.Recipe).OrderBy(s => Distance(p, s.transform)).FirstOrDefault();
            if (s)
            {
                free.Remove(s);
                Moved(p, s);
                continue;
            }
            Spawn(Blueprint.Recipe(p.Recipe)._builtPrefab, new Vector3(p.X, p.Y, p.Z), Quaternion.Euler(0, p.Yaw, 0));
            made++;
        }
        if (made > 0) RLog.Msg($"[BringThePrinter] {made} of {State.Printers.Count} rebuilt printers were not in the loaded world: put back");
        Fresh.Clear();
    }

    // Entries Track made this session, for structures with no saved printer at their spot.
    static readonly HashSet<Placed> Fresh = new();

    static void Moved(Placed p, ElectricDeviceScrewStructure s)
    {
        Where(p, s.transform);
        var b = Rebuilt.FirstOrDefault(b => b.Structure == s);
        if (b == null || b.Placed == p) return; // not tracked yet: Track finds it at its new spot
        State.Printers.Remove(b.Placed);
        Fresh.Remove(b.Placed);
        b.Placed = p;
        if (b.Printer && !BoltNetwork.isClient) Restore(b);
    }

    public static void Track(ElectricDeviceScrewStructure structure)
    {
        if (Rebuilt.Any(b => b.Structure == structure)) return;
        var t = structure.transform;
        var id = structure._recipe._id;
        var built = new Built { Structure = structure, Power = structure.GetComponent<PowerFlowIndicator>() };
        built.Placed = State.Printers.Where(p => p.Recipe == id && Distance(p, t) < Match && Rebuilt.All(b => b.Placed != p)).OrderBy(p => Distance(p, t)).FirstOrDefault();
        if (built.Placed == null)
        {
            built.Placed = new Placed { Recipe = id };
            Where(built.Placed, t);
            State.Printers.Add(built.Placed);
            Fresh.Add(built.Placed);
        }
        structure._device.ToggleState(true);
        foreach (var l in structure.GetComponentsInChildren<ElectricLight>(true).Where(l => l._materialPropertyBlock == null)) l._materialPropertyBlock = new MaterialPropertyBlock();
        Rebuilt.Add(built);
        if (!BoltNetwork.isClient) Attach(built, Spawn(built.IsPrinter ? _printerPrefab : _laptopPrefab, t.position, t.rotation));
        if (LoaderEnvironment.IsDedicatedServer) Idle();
    }

    static void Attach(Built b, GameObject device)
    {
        b.Printer = device.GetComponent<Resin3dPrinter>();
        b.Laptop = device.GetComponent<Resin3dPrinterLaptop>();
        if (b.Printer)
        {
            var p = b.Structure.transform.position;
            b.Printer._printerName = $"BringThePrinter_{p.x:F1}_{p.y:F1}_{p.z:F1}";
            b.Printer._connectedLaptop = null;
            if (!BoltNetwork.isClient) Restore(b);
            b.Printer.UpdateUI(true);
        }
        else b.Laptop._connectedPrinter = null;
        Power(b, false);
        Follow(b);
    }

    // The game puts a structure built on a raft (or on a table the raft carries) under the raft, and the raft no longer
    // collides with it. The printer or laptop itself is another object: it goes there too, at the structure's own spot,
    // or the raft would leave it behind floating where it was built, and be stuck against it.
    static void Follow(Built b)
    {
        if (!b.Device || !b.Structure) return;
        var s = b.Structure.transform;
        var parent = s.parent;
        var key = parent ? parent.Pointer : IntPtr.Zero;
        if (key == b.Parent) return;
        b.Parent = key;
        var d = b.Device.transform;
        var raft = RaftOf(parent);
        if (!raft)
        {
            // On the ground, a table...: where it always was.
            if (d.parent) d.SetParent(null, false);
            d.SetPositionAndRotation(s.position, s.rotation);
            return;
        }
        d.SetParent(parent, false);
        d.SetLocalPositionAndRotation(s.localPosition, s.localRotation);
        raft.SetIgnoreCollidersOnChild(d, true);
    }

    // (By hand: GetComponentInParent skips a raft the game has switched off while nobody is near it.)
    static RaftController RaftOf(Transform t)
    {
        for (; t; t = t.parent)
            if (t.GetComponent<RaftController>() is { } raft) return raft;
        return null;
    }

    static void Adopt()
    {
        // Copies of our own printers and laptops only (never a bunker one), not taken yet.
        var taken = new HashSet<IntPtr>(Rebuilt.Where(b => b.Device).Select(b => b.Device.gameObject.Pointer));
        var free = KnownPrinters.Where(p => p).Select(p => p.gameObject)
            .Concat(KnownLaptops.Where(l => l).Select(l => l.gameObject))
            .Where(g => !taken.Contains(g.Pointer) && g.GetComponent<BoltEntity>() is { } e && (e._prefabId == PrinterDevice || e._prefabId == LaptopDevice)).ToList();
        if (free.Count == 0) return;
        // Closest pairs first, up to 2 m apart: the host sends each copy where it stands at that moment, and on a raft
        // that is moving, the structure here may be a little behind.
        var pairs = (from b in Rebuilt
                     where !b.Device && b.Structure
                     from g in free
                     where (g.GetComponent<Resin3dPrinter>() != null) == b.IsPrinter
                     let d = Vector3.Distance(g.transform.position, b.Structure.transform.position)
                     where d < 2f
                     orderby d
                     select (b, g)).ToList();
        foreach (var (b, g) in pairs)
            if (!b.Device && taken.Add(g.Pointer)) Attach(b, g);
    }

    static void Prune() => Rebuilt.RemoveAll(b =>
    {
        if (b.Structure) return false;
        State.Printers.Remove(b.Placed);
        if (b.Device && !BoltNetwork.isClient) Destroy(b.Device.gameObject);
        return true;
    });

    internal static void GiveBack(int id, Vector3 position) => SpawnPickup(id, position);

    static void SpawnPickup(int id, Vector3 position)
    {
        if (Physics.Raycast(position, Vector3.down, out var hit, 5f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) position = hit.point;
        Drops.Add((id, Spawn(ItemTools.GetPickupPrefab(id).gameObject, position, Quaternion.Euler(0, UnityEngine.Random.Range(0f, 360f), 0))));
    }

    static void Broken(Station s, bool laptop)
    {
        if (!Stations.Contains(s)) return;
        if (BoltNetwork.isClient)
        {
            Node(laptop ? s.Laptop : s.Printer).RepairBreak();
            Net.Request(s.Printer.transform.position, laptop ? 2 : 1);
            return;
        }
        if (laptop) DropLaptop(s);
        else Break(s);
        Broadcast();
    }

    static void Requested(Vector3 printer, int kind)
    {
        if (kind == 0)
        {
            _sent = null;
            return;
        }
        var s = StationAt(printer);
        if (s != null) Broken(s, kind == 2);
    }

    static void Break(Station s)
    {
        if (!Active(s.Printer)) return;
        Show(s.Printer, false);
        SpawnPickup(PartsId, s.Printer.transform.position + Vector3.up * 0.4f);
    }

    static void DropLaptop(Station s)
    {
        if (!Active(s.Laptop)) return;
        if (s.Printer.IsPrinting)
        {
            Node(s.Laptop).RepairBreak();
            return;
        }
        Show(s.Laptop, false);
        SpawnPickup(LaptopId, s.Laptop.transform.position + Vector3.up * 0.3f);
    }

    // Bunker printers and laptops are Bolt entities with _detachOnDisable: SetActive(false) detaches them from the
    // network for good (desync, errors, players unable to join). Hide them instead and keep the GameObject active.
    static void Show(Component device, bool on)
    {
        if (Active(device) == on) return;
        if (on) Node(device).RepairBreak();
        else
        {
            Exit(device);
            Sound(device, "Break", device.transform.position);
        }
        var go = device.gameObject;
        foreach (var r in go.GetComponentsInChildren<Renderer>(true)) r.forceRenderingOff = !on;
        if (on)
        {
            if (Hidden.Remove(go.Pointer, out var off))
                foreach (var b in off.Where(b => b)) Enable(b, true);
            return;
        }
        var list = new List<Component>();
        foreach (var c in go.GetComponentsInChildren<Collider>(true).Where(c => c.enabled)) list.Add(c);
        foreach (var c in go.GetComponentsInChildren<Canvas>(true).Where(c => c.enabled)) list.Add(c);
        foreach (var l in go.GetComponentsInChildren<Light>(true).Where(l => l.enabled)) list.Add(l);
        foreach (var c in list) Enable(c, false);
        Hidden[go.Pointer] = list;
    }

    static void Enable(Component c, bool on)
    {
        if (c.TryCast<Collider>() is { } col) col.enabled = on;
        else if (c.TryCast<Behaviour>() is { } b) b.enabled = on;
    }

    static List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> CurrentState() =>
        Stations.Where(s => s.Printer && s.Laptop).Select(s => (s.Printer.transform.position, Active(s.Printer), Active(s.Laptop))).ToList();

    static void Broadcast()
    {
        if (!BoltNetwork.isServer) return;
        var state = CurrentState();
        var key = string.Join(";", state.Select(s => $"{s.Item1}{s.Item2}{s.Item3}"));
        if (key == _sent) return;
        _sent = key;
        Net.Broadcast(state);
    }

    static void Apply(List<(Vector3 Printer, bool PrinterOn, bool LaptopOn)> state)
    {
        _remote = state;
        foreach (var (at, printerOn, laptopOn) in state)
        {
            var s = StationAt(at);
            if (s == null) continue;
            Show(s.Printer, printerOn);
            Show(s.Laptop, laptopOn);
        }
    }

    static bool Active(Component c) => c.gameObject.activeSelf && !Hidden.ContainsKey(c.gameObject.Pointer);

    // Nearest player, so a bunker printer never respawns next to a client who just broke it.
    static float Distance(Component c)
    {
        var d = LocalPlayer.Transform ? Vector3.Distance(c.transform.position, LocalPlayer.Transform.position) : float.MaxValue;
        if (BoltNetwork.isRunning && PlayerTracker.Instance)
            foreach (var p in PlayerTracker.Instance.AllPlayers)
                if (p) d = Mathf.Min(d, Vector3.Distance(c.transform.position, p.transform.position));
        return d;
    }

    static float _retryAt;

    public static void Tick()
    {
        // The blueprint system was not ready when the world started: the printers come up as soon as it is.
        if (_template == null && _retryAt > 0 && Time.time > _retryAt) { _retryAt = 0; Init(); }
        if (_blueprintsAt >= 0 && _template != null && Time.time > _blueprintsAt) Blueprints();
        if (_template == null || !LocalPlayer.Transform && !LoaderEnvironment.IsDedicatedServer) return;
        Update();
        if (LocalPlayer.Transform && LocalPlayer.IsInWorld && (_near || _grabbed || _shown != null)) Focus();
    }

    static void Update()
    {
        if (Time.time < _nextTick) return;
        _nextTick = Time.time + 0.25f;
        Prune();
        _near = Near();
        if (BoltNetwork.isClient && Rebuilt.Any(b => !b.Device)) Adopt();
        foreach (var b in Rebuilt)
        {
            Power(b, b.Powered);
            Follow(b);
        }
        if (LoaderEnvironment.IsDedicatedServer) Idle();

        if (Time.time < _nextScan) return;
        _nextScan = Time.time + 1f;
        // Wire walks allocate and grow with the power grid: once a second is enough.
        foreach (var b in Rebuilt.Where(b => b.Laptop)) Dedupe(b.Laptop);
        Connect();
        RefreshStations();
        if (!LoaderEnvironment.IsDedicatedServer) Models();
        if (BoltNetwork.isClient) return;
        foreach (var s in Stations.Where(s => (!Active(s.Printer) || !Active(s.Laptop)) && Distance(s.Printer) > RespawnDistance))
        {
            Show(s.Printer, true);
            Show(s.Laptop, true);
        }
        Broadcast();
    }

    // Focus raycasts every frame, so only while the player is close to a printer or laptop.
    static bool Near()
    {
        if (!LocalPlayer.Transform) return false;
        var at = LocalPlayer.Transform.position;
        const float range = (Reach + 3f) * (Reach + 3f);
        foreach (var b in Rebuilt)
            if (b.Structure && (b.Structure.transform.position - at).sqrMagnitude < range) return true;
        foreach (var s in Stations)
            if (s.Printer && ((s.Printer.transform.position - at).sqrMagnitude < range || s.Laptop && (s.Laptop.transform.position - at).sqrMagnitude < range)) return true;
        return false;
    }

    // Our laptops are clones of a bunker laptop whose Start already ran. Mods that add blueprints in Laptop.Start
    // (e.g. Printable ammo) add them again to each clone: drop duplicate ids and destroyed blueprints.
    static void Dedupe(Resin3dPrinterLaptop laptop)
    {
        var list = laptop._availableBlueprints;
        if (list == null) return;
        var seen = new HashSet<int>();
        for (var i = 0; i < list.Count; i++)
            if (!list[i] || !seen.Add(list[i].Id)) list.RemoveAt(i--);
        if (laptop._currentBlueprintIndex >= list.Count) laptop._currentBlueprintIndex = 0;
    }

    static void Idle()
    {
        foreach (var b in Rebuilt)
        {
            if (b.Printer) b.Printer.enabled = b.Printer._connectedLaptop;
            if (b.Laptop) b.Laptop.enabled = b.Laptop._connectedPrinter;
        }
    }

    static bool Wired(Wire from, Wire to)
    {
        var seen = new HashSet<IntPtr> { from.Pointer };
        var queue = new Queue<Wire>(new[] { from });
        while (queue.Count > 0)
            foreach (var w in queue.Dequeue()._connectedWires.ToArray().Select(c => c.TryCast<Wire>()).Where(c => c))
            {
                if (w.Pointer == to.Pointer) return true;
                if (seen.Add(w.Pointer) && !w.GetComponent<ElectricDevice>() && !w.GetComponentInChildren<PowerSource>(true)) queue.Enqueue(w);
            }
        return false;
    }

    static bool Busy(Built p) => p.Printer.IsPrinting || p.Printer.HasCompletedPrintsOnTheBed;

    static void Connect()
    {
        var laptops = Rebuilt.Where(b => b.Laptop).ToList();
        foreach (var l in laptops) l.Linked = l.On == true ? Rebuilt.Where(p => p.Printer && p.On == true && Wired(l.Wire, p.Wire)).OrderBy(p => p.Structure.transform.position.x).ThenBy(p => p.Structure.transform.position.z).ToList() : new List<Built>();
        foreach (var l in laptops) l.Jammed = l.On == true && laptops.Any(o => o != l && o.On == true && (o.Linked.Intersect(l.Linked).Any() || Wired(l.Wire, o.Wire)));
        foreach (var l in laptops)
        {
            if (l.Jammed) l.Linked = new List<Built>();
            var current = l.Linked.FirstOrDefault(p => p.Printer == l.Laptop._connectedPrinter);
            if (!BoltNetwork.isClient && current != null && Busy(current) && !l.Laptop._isFocused) current = l.Linked.FirstOrDefault(p => !Busy(p)) ?? current;
            Select(l, current ?? l.Linked.FirstOrDefault(p => !Busy(p)) ?? l.Linked.FirstOrDefault());
        }
        foreach (var p in Rebuilt.Where(b => b.Printer && b.Printer._connectedLaptop))
        {
            if (Rebuilt.Any(l => l.Laptop && l.Laptop == p.Printer._connectedLaptop && l.Linked.Contains(p))) continue;
            p.Printer._connectedLaptop = null;
            p.Printer._networkPrinterLaptopSet = false;
        }
    }

    static void Select(Built l, Built p)
    {
        var printer = p?.Printer;
        if ((l.Laptop._connectedPrinter?.Pointer ?? IntPtr.Zero) == (printer?.Pointer ?? IntPtr.Zero)) return;
        l.Laptop._connectedPrinter = printer;
        l.Laptop._networkPrinterSet = false;
        l.Laptop._hasPrinted = p != null && Busy(p);
        if (p == null) return;
        printer._connectedLaptop = l.Laptop;
        printer._networkPrinterLaptopSet = false;
    }

    static void Cycle(Built l, bool local)
    {
        if (l.Linked.Count < 2) return;
        var next = l.Linked[(l.Linked.FindIndex(p => p.Printer == l.Laptop._connectedPrinter) + 1) % l.Linked.Count];
        Select(l, next);
        if (!local) return;
        Sound("LaptopOn", next.Structure.transform.position);
        Message($"Printer {l.Linked.IndexOf(next) + 1} of {l.Linked.Count}   [R] next printer");
        if (BoltNetwork.isClient) Switcher.Request(l, next);
    }

    static void Focus()
    {
        var target = Looked();
        if (_grabbed && _grabbed != target)
        {
            Exit(_grabbed);
            _grabbed = null;
        }
        if (target && !Focused(target))
        {
            if (target is Resin3dPrinter printer) printer.GrabEnter();
            else ((Resin3dPrinterLaptop)target).GrabEnter();
            _grabbed = target;
        }
        var laptop = Rebuilt.FirstOrDefault(b => b.Laptop && b.Laptop._isFocused && (b.Linked.Count > 1 || b.Jammed));
        if (laptop != _shown && laptop?.Jammed == true) Message("No connection: another laptop is interfering");
        else if (laptop != _shown && laptop != null) Message($"Printer {laptop.Linked.FindIndex(p => p.Printer == laptop.Laptop._connectedPrinter) + 1} of {laptop.Linked.Count}   [R] next printer");
        _shown = laptop;
        if (laptop != null && InputSystem.InputMapping.@default.Reload.WasPerformedThisFrame()) Cycle(laptop, true);
    }

    static bool Focused(Component device) => device is Resin3dPrinter printer ? printer._isFocused : ((Resin3dPrinterLaptop)device)._isFocused;

    static IEnumerable<RaycastHit> Hits()
    {
        var cam = LocalPlayer.MainCamTr;
        foreach (var hit in Physics.RaycastAll(cam.position, cam.forward, Reach, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Collide).OrderBy(h => h.distance))
        {
            if (hit.collider.transform.IsChildOf(LocalPlayer.Transform)) continue;
            yield return hit;
            if (!hit.collider.isTrigger) yield break;
        }
    }

    static Component Looked()
    {
        foreach (var hit in Hits())
        {
            var t = hit.collider.transform;
            var built = Rebuilt.FirstOrDefault(b => b.Device && b.Structure && (t.IsChildOf(b.Structure.transform) || t.IsChildOf(b.Device.transform)));
            if (built != null) return built.On == true ? built.Device : null;
            var station = Target(hit);
            if (station) return station;
        }
        return null;
    }

    static void Message(string text)
    {
        if (HudGui._instance) HudGui._instance.DisplayGeneralMessage(text, 3, null);
    }

    static void Power(Built b, bool on)
    {
        if (!b.Device) return;
        if (b.Printer && b.Printer.IsPrinting && on == (b.Held == true) && !BoltNetwork.isClient)
        {
            b.Held = !on && !b.Printer.IsPaused;
            if (on) b.Printer.ResumePrint();
            else if (b.Held == true) b.Printer.PausePrint();
        }
        if (b.On == on) return;
        if (!on) Exit(b.Device);
        if (b.On.HasValue) Sound(b.Device, on ? "On" : "Off", b.Structure.transform.position);
        b.On = on;
        foreach (var c in b.Device.GetComponentsInChildren<Canvas>(true)) c.enabled = on;
        foreach (var c in b.Device.GetComponents<Collider>().Where(c => c.isTrigger)) c.enabled = on;
        foreach (var l in b.Device.GetComponentsInChildren<Light>(true)) l.enabled = on;
    }

    static void Exit(Component device)
    {
        if (device is Resin3dPrinter printer) printer.GrabExit();
        else ((Resin3dPrinterLaptop)device).GrabExit();
    }

    static Component Target(RaycastHit hit)
    {
        var target = (Component)hit.collider.GetComponentInParent<Resin3dPrinterLaptop>() ?? hit.collider.GetComponentInParent<Resin3dPrinter>();
        return target && Stations.Any(s => s.Printer == target || s.Laptop == target) ? target : null;
    }

    public static Component Target() => Hits().Select(Target).FirstOrDefault(t => t);

    public static void BreakDebug()
    {
        var target = Target();
        if (target) Node(target).ForceBreak();
    }

    public static void SpawnDebug()
    {
        if (_template == null || BoltNetwork.isClient) { RLog.Error("Load a game as host first"); return; }
        var pos = SonsTools.GetPositionInFrontOfPlayer(2f, 0f);
        var rotation = Quaternion.Euler(0, LocalPlayer.Transform.eulerAngles.y + 180f, 0);
        Spawn(Blueprint.Recipe(Blueprint.PrinterRecipeId)._builtPrefab, pos, rotation);
        Spawn(Blueprint.Recipe(Blueprint.LaptopRecipeId)._builtPrefab, pos + rotation * Vector3.right * 1.2f, rotation);
    }

    [HarmonyPatch(typeof(ScrewStructureManager), "Sons_Save_ISaveGameSerializer_Sons_Crafting_Structures_ScrewStructureManager_ScrewStructuresData__OnDeserialize")]
    static class LoadPatch
    {
        static void Prefix()
        {
            try { Activate(); }
            catch (Exception e) { RLog.Error(e); }
        }
    }

    [HarmonyPatch(typeof(PrefabDatabase), nameof(PrefabDatabase.Find))]
    static class FindPatch
    {
        static void Prefix(PrefabId id)
        {
            if (id.Value < Blueprint.PrinterRecipeId - 1 || id.Value > LaptopPickup) return;
            // (Bolt needs our blueprints right now: a guest joining sees placed ones. Still waiting for them: try now.)
            if (_template != null)
            {
                if (_blueprintsAt >= 0) try { Blueprints(); } catch (Exception e) { RLog.Error(e); }
                return;
            }
            try { Activate(); }
            catch (Exception e) { RLog.Error(e); }
        }
    }

    [HarmonyPatch(typeof(ScrewStructureDestruction), nameof(ScrewStructureDestruction.DestroyStructure))]
    static class DestroyPatch
    {
        static void Prefix(ScrewStructureDestruction __instance)
        {
            var built = Of(__instance);
            if (built == null || !built.Device) return;
            Exit(built.Device);
            if (BoltNetwork.isClient) return;
            Sound(built.Device, "Break", __instance.transform.position);
            SpawnPickup(built.IsPrinter ? PartsId : LaptopId, __instance.transform.position + Vector3.up * 0.4f);
            Destroy(built.Device.gameObject);
        }
    }

    [HarmonyPatch(typeof(ScrewStructureDestruction), nameof(ScrewStructureDestruction.IImpactReceiver_OnImpact))]
    static class HitPatch
    {
        static void Postfix(ScrewStructureDestruction __instance)
        {
            var built = Of(__instance);
            if (built != null) Hit(built.IsPrinter, built.Structure.GetComponent<BoxCollider>());
        }
    }

    [HarmonyPatch(typeof(Resin3dPrinterLaptop), nameof(Resin3dPrinterLaptop.OnStart3dPrintJob))]
    static class PrintButtonPatch
    {
        static void Postfix(Resin3dPrinterLaptop __instance) => PrintAllPatch.Postfix(__instance);
    }

    [HarmonyPatch(typeof(Resin3dPrinterLaptop), nameof(Resin3dPrinterLaptop.StartPrint))]
    static class PrintAllPatch
    {
        static bool _busy;

        public static void Postfix(Resin3dPrinterLaptop __instance)
        {
            if (_busy) return;
            var l = Rebuilt.FirstOrDefault(b => b.Laptop == __instance);
            var first = l?.Linked.FirstOrDefault(p => p.Printer == __instance._connectedPrinter);
            var job = first != null && __instance._availableBlueprints != null && __instance._currentBlueprintIndex < __instance._availableBlueprints.Count ? __instance._availableBlueprints[__instance._currentBlueprintIndex] : null;
            if (!job) return;
            _busy = true;
            try
            {
                foreach (var p in l.Linked.Where(p => p != first && p.Printer && !Busy(p) && p.Printer.CurrentResinVolume >= job.RequiredResin).ToList())
                {
                    Select(l, p);
                    __instance.StartPrint(false);
                }
            }
            finally
            {
                _busy = false;
                Select(l, first);
            }
        }
    }

    [HarmonyPatch(typeof(PowerGrid), nameof(PowerGrid.StartPowerUpOrDownEvent))]
    static class GridSoundPatch
    {
        static bool Prefix(MonoBehaviour closestDevice) => !closestDevice || Of(closestDevice) == null;
    }

    [HarmonyPatch(typeof(Resin3dPrinter))]
    static class PrinterSeenPatch
    {
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinter.Start))] static void Start(Resin3dPrinter __instance) => Seen(__instance);
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinter.Attached))] static void Attached(Resin3dPrinter __instance) => Seen(__instance);
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinter.SetupPrinterFromNetwork))] static void Setup(Resin3dPrinter __instance) => Seen(__instance);
    }

    [HarmonyPatch(typeof(Resin3dPrinterLaptop))]
    static class LaptopSeenPatch
    {
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinterLaptop.Start))] static void Start(Resin3dPrinterLaptop __instance) => Seen(__instance);
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinterLaptop.Attached))] static void Attached(Resin3dPrinterLaptop __instance) => Seen(__instance);
        [HarmonyPostfix, HarmonyPatch(nameof(Resin3dPrinterLaptop.SetupPrinterFromNetwork))] static void Setup(Resin3dPrinterLaptop __instance) => Seen(__instance);
    }

    [HarmonyPatch(typeof(ElectricDeviceScrewStructure), nameof(ElectricDeviceScrewStructure.Start))]
    static class StartPatch
    {
        static void Postfix(ElectricDeviceScrewStructure __instance)
        {
            if (Blueprint.IsOurs(__instance._recipe)) Track(__instance);
        }
    }
}

// Bolt reports some SonsSdk packets as lost (they are raw, so Bolt has no record of them) and then throws a
// NullReferenceException in EventChannel.Lost for each. The lost "packet" is null for them; skip those.
[HarmonyPatch(typeof(BoltConnection), "PacketLost")]
static class SdkPacketLostFix
{
    static bool Prefix(Bolt.Packet packet) => packet != null;
}
