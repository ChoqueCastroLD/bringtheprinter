using SonsSdk;
using SonsSdk.Attributes;

namespace BringThePrinter;

public class BringThePrinter : SonsMod, ICustomSaveable<Printers.Data>, IOnGameActivatedReceiver, IOnBeforeLoadSaveReceiver
{
    // Only on the official RedLoader (OfficialLoader.cs): on Modstoke the mod is not registered at all.
    protected override void OnPreSupportModule() => OfficialLoader.Check("Bring the Printer");

    static readonly System.Collections.Generic.HashSet<string> Seen = new();
    bool _setup;

    static void Tick()
    {
        try { Printers.Tick(); }
        catch (System.Exception e) { if (Seen.Add(e.Message)) RedLoader.RLog.Error("[BringThePrinter] " + e); }
    }

    public string Name => "BringThePrinter";
    public bool IncludeInPlayerSave => false;
    public Printers.Data Save() => Printers.Save();
    public void Load(Printers.Data obj) => Printers.Load(obj);

    protected override void OnSdkInitialized()
    {
        if (OfficialLoader.Missing) return;
        Setup();
    }

    public void OnBeforeLoadSave()
    {
        if (OfficialLoader.Missing) return;
        Setup();
        Printers.RegisterItems();
    }

    void Setup()
    {
        if (_setup) return;
        _setup = true;
        Printers.RegisterItems();
        SonsSaveTools.Register(this);
        RedLoader.GlobalEvents.OnUpdate.Subscribe(Tick);
        SonsSdk.Networking.Packets.Register(Printers.Net);
        SonsSdk.Networking.Packets.Register(Printers.Switcher);
        // (A new game or a save picked on the death screen goes straight to the loading scene, never by the title.)
        SdkEvents.OnSonsSceneInitialized.Subscribe(s => { if (s != ESonsScene.Game) Printers.Clear(); });
    }

    public BringThePrinter() => HarmonyPatchAll = true;

    public void OnGameActivated()
    {
        if (OfficialLoader.Missing) return;
        Printers.Activate();
    }

    protected override void OnGameStart()
    {
        if (OfficialLoader.Missing) return;
        Setup();
        Printers.Init();
    }

    [DebugCommand("spawnprinter")]
    static void SpawnPrinter(string args) => Printers.SpawnDebug();

    [DebugCommand("breakprinter")]
    static void BreakPrinter(string args) => Printers.BreakDebug();
}
