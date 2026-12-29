using System.Collections;
using RedLoader;
using Sons.Crafting.Structures;
using Sons.Electricity;
using Sons.Weapon;
using SonsSdk;
using SonsSdk.Building;
using SonsSdk.Networking;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BringThePrinter;

public static class Blueprint
{
    public const int PrinterRecipeId = 7390739;
    public const int LaptopRecipeId = 7390740;
    const int LegLampRecipeId = 85;
    const string PageTitle = "BLUEPRINT_PAGE_3D_PRINTER";
    static readonly int[] PrinterIngredients = { Printers.PartsId, 416, 416, 418, 418, 418, 418, 419, 419 };
    static ScrewStructureRegistration _printer, _laptop;
    static Texture2D _page;

    public class Pending
    {
        public int Recipe = PrinterRecipeId;
        public float X, Y, Z, Yaw;
        public int Added;
    }

#if DEBUG
    static int _testNull = int.TryParse(System.Environment.GetEnvironmentVariable("BTP_TEST_NULLTEMPLATE"), out var n) ? n : 0;
#endif

    public static bool IsOurs(StructureRecipe recipe) => recipe && (recipe._id == PrinterRecipeId || recipe._id == LaptopRecipeId);

    public static StructureRecipe Recipe(int id) => CustomBlueprintManager.GetProcessedRecipes().First(r => r._id == id);

    /// <summary>The SDK's blueprint template (made from the lean-to when the game activates). In some games it is not
    /// there yet when the world starts (crash reports: a null instantiate in SetupObjectAsCraftingNode), so it is made
    /// here if needed; false while the game cannot make it yet.</summary>
    public static bool Ready()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var field = typeof(CustomBlueprintManager).GetField("_craftingNodePrefab", flags);
        if (field == null) return true; // another SDK: let it do its own thing
        if (field.GetValue(null) is StructureCraftingNode node && node) return true;
        try { typeof(CustomBlueprintManager).GetMethod("InitializePrefabs", flags)?.Invoke(null, null); }
        catch (System.Exception e) { RLog.Msg("Bring the Printer: blueprints not ready yet (" + (e.InnerException ?? e).Message + ")"); }
        return field.GetValue(null) is StructureCraftingNode made && made;
    }

    /// <summary>False when the SDK's template is not there (asked again later).</summary>
    public static bool Register(Transform printer, Transform laptop)
    {
        if (_laptop == null)
        {
            // (both or neither: a registration that threw halfway is finished on the next try)
            _printer ??= Registration(printer, PrinterRecipeId, "3DPrinterRecipe", PrinterIngredients);
            _laptop = Registration(laptop, LaptopRecipeId, "3DPrinterLaptopRecipe", Printers.LaptopId);
            CustomBlueprintManager.OnCraftingNodeCreated.Subscribe(OnNodeCreated);
            _page = AssetLoaders.LoadTextureFromAssembly(typeof(Blueprint).Assembly, "Resources.BookPage.png");
            _page.hideFlags = HideFlags.HideAndDontSave;
        }

        // (Checked right before each: the template is what the SDK copies, and it was found missing at this point.)
        if (!Ready()) return false;
#if DEBUG
        // Test only: BTP_TEST_NULLTEMPLATE=n empties the SDK's template here for the first n tries, as found on players' PCs.
        if (_testNull-- > 0) typeof(CustomBlueprintManager).GetField("_craftingNodePrefab", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.SetValue(null, null);
#endif
        CustomBlueprintManager.SetupObjectAsCraftingNode(_printer);
        if (!Ready()) return false;
        CustomBlueprintManager.SetupObjectAsCraftingNode(_laptop);
        StructureCraftingSystem.TryGetInstance(out var system);
        system._recipeDatabase.TryGetRecipeById(LegLampRecipeId, out var lamp);
        var printerRecipe = Recipe(PrinterRecipeId);
        var laptopRecipe = Recipe(LaptopRecipeId);
        foreach (var r in new[] { printerRecipe, laptopRecipe })
        {
            Pin(r._builtPrefab);
            Pin(r._structureNodePrefab);
        }
        // (Built swaps in the printer's own structure: the SDK's first copy is left over, and hidden too)
        var sdkBuilt = new[] { printerRecipe._builtPrefab, laptopRecipe._builtPrefab };
        Built(printerRecipe, lamp, printer, 20f, new Vector3(1, -1, 1), 0.45f, Printers.PrinterEntity);
        Built(laptopRecipe, lamp, laptop, 5f, new Vector3(1, -1, 1), 0f, Printers.LaptopEntity);
        Templates.Hide(_printer.prefab, printerRecipe._structureNodePrefab, printerRecipe._builtPrefab, _laptop.prefab, laptopRecipe._structureNodePrefab, laptopRecipe._builtPrefab, sdkBuilt[0], sdkBuilt[1]);
        LocalizationTools.ItemsTable.AddEntry(PageTitle, "3D Printer");
        var pages = ItemTools.GetHeldPrefab(ItemTools.Identifiers.BlueprintBook).GetComponent<BlueprintBookController>()._pages._pages;
        var found = false;
        for (var i = 0; i < pages.Count; i++)
            if (pages[i]._topRecipe == printerRecipe) found = true;
        if (!found)
        {
            CustomBlueprintManager.CreateBookPage(printerRecipe, laptopRecipe, _page);
            pages[pages.Count - 1]._pageTitleLocalizationId = PageTitle;
        }
        foreach (var (recipe, name) in new[] { (printerRecipe, "3D Printer"), (laptopRecipe, "Printer Laptop") })
            if (!string.IsNullOrEmpty(recipe._localizationId)) LocalizationTools.ItemsTable.AddEntry(recipe._localizationId, name);
        return true;
    }

    // A registration that throws leaves the SDK's copy of our model at the world origin, in the open scene.
    public static void DropLeftovers()
    {
        var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (!scene.IsValid()) return;
        var dropped = 0;
        foreach (var go in scene.GetRootGameObjects())
            if (go && (go.name == $"BringThePrinter{PrinterRecipeId}(Clone)" || go.name == $"BringThePrinter{LaptopRecipeId}(Clone)"))
            {
                Object.Destroy(go);
                dropped++;
            }
        if (dropped > 0) RLog.Msg($"[BringThePrinter] removed {dropped} leftover model(s) of the failed registration");
    }

    static ScrewStructureRegistration Registration(Transform source, int id, string name, params int[] ingredients)
    {
        var prefab = new GameObject("BringThePrinter" + id);
        var model = Printers.Model(source, 0).transform;
        model.SetParent(prefab.transform, false);
        var targets = ingredients.Length == 1
            ? new List<GameObject> { model.gameObject }
            : model.GetComponentsInChildren<MeshRenderer>(true).OrderBy(r => r.name != "Body").Select(r => r.gameObject).ToList();
        if (targets.Count != ingredients.Length) RLog.Warning($"{name} has {targets.Count} meshes, expected {ingredients.Length}");
        for (var i = 0; i < targets.Count && i < ingredients.Length; i++)
        {
            var ingredient = targets[i].AddComponent<StructureCraftingNodeIngredient>();
            ingredient.OnValidate();
            ingredient._itemId = ingredients[i];
            ingredient._requiresAllPreviousIngredients = true;
        }
        prefab.DontDestroyOnLoad().HideAndDontSave();
        return new ScrewStructureRegistration(prefab, id, name);
    }

    static void Built(StructureRecipe recipe, StructureRecipe lamp, Transform device, float drain, Vector3 corner, float hp, int entity)
    {
        recipe._alignToSurface = false;
        if (recipe._builtPrefab && recipe._builtPrefab.GetComponent<ElectricDeviceScrewStructure>()) return;
        if (recipe._builtPrefab) EntityManager.UnregisterPrefab(recipe._builtPrefab.GetComponent<BoltEntity>());
        var built = Object.Instantiate(lamp._builtPrefab, Printers.Holder);
        built.name = recipe.name.Replace("Recipe", "Structure");
        Object.DestroyImmediate(built.transform.Find("Renderables").gameObject);
        Object.DestroyImmediate(built.GetComponent<StructureDynamicParentColliderLodCallbacks>());
        foreach (var c in built.GetComponents<Collider>()) Object.DestroyImmediate(c);
        built.GetComponent<ElectricDeviceScrewStructure>()._recipe = recipe;
        var destruction = built.GetComponent<ScrewStructureDestruction>();
        destruction._renderablesRootOverride = null;
        destruction._impactMaterialType = AudioImpactMaterial.None;
        destruction._impactParticleType = Sons.VFX.ParticleTypes.HitStone;
        destruction._structureHp = destruction._currentHp = Mathf.Max(1, Mathf.CeilToInt(destruction._structureHp * hp));
        var light = built.GetComponent<ElectricLight>();
        light._lights.Clear();
        light._lightRenderers.Clear();
        light._powerDrain = drain;
        var flow = built.GetComponent<PowerFlowIndicator>();
        flow._hasPowerObjects.Clear();
        flow._noPowerObjects.Clear();
        flow._overloadedObjects.Clear();
        var off = built.GetComponent<ElectricDevicePoweredOff>();
        off._poweredOnObjects = new(0);
        off._poweredOnBehaviours = new(0);
        off._materialSwapData = new(0);

        Object.DestroyImmediate(built.transform.Find("Collision").gameObject);
        Object.DestroyImmediate(built.transform.Find("DeviceSwitch").gameObject);
        var bounds = Printers.LocalBounds(device);
        var box = built.AddComponent<BoxCollider>();
        box.center = bounds.center;
        box.size = bounds.size;
        var hook = built.transform.Find("WireHookPoint");
        hook.localPosition = bounds.center + Vector3.Scale(bounds.extents - Vector3.one * 0.03f, corner);
        var capsule = hook.GetComponent<CapsuleCollider>();
        capsule.center = Vector3.zero;
        capsule.height = 0.3f;
        Printers.Network(built, entity);
        recipe._builtPrefab = built;
    }

    // Placed blueprints only. In multiplayer every placed node is a Bolt entity and lives in DontDestroyOnLoad, so a DDOL
    // node counts when its entity is attached; the SDK's templates (DDOL, no attached entity, at the origin) never do.
    static List<StructureCraftingNode> Nodes() => Resources.FindObjectsOfTypeAll<StructureCraftingNode>()
        .Where(n => IsOurs(n._recipe) && n.gameObject.scene.IsValid() && n.transform.position != Vector3.zero
            && (n.gameObject.scene.name != "DontDestroyOnLoad" || n.GetComponent<BoltEntity>() is { } e && e.isAttached)).ToList();

    // (A client's copy of the world is not the world: it keeps nothing, or its unconfirmed nodes would come back as real
    // blueprints wherever that save is loaded.)
    public static List<Pending> Save() => BoltNetwork.isClient ? new List<Pending>() : Nodes().Select(n => new Pending
    {
        Recipe = n._recipe._id, X = n.transform.position.x, Y = n.transform.position.y, Z = n.transform.position.z, Yaw = n.transform.eulerAngles.y, Added = n.CountAddedIngredients()
    }).ToList();

    public static void Restore(List<Pending> pending) => RestoreRoutine(pending.ToList()).RunCoro();

    static IEnumerator RestoreRoutine(List<Pending> pending)
    {
        // Each Nodes() is a search through every loaded object: skip it when there is nothing to put back.
        if (pending == null || pending.Count == 0 || !StructureCraftingSystem.TryGetInstance(out var system)) yield break;
        var existing = Nodes();
        var placed = new List<(Pending Data, Vector3 Position)>();
        foreach (var p in pending)
        {
            var position = new Vector3(p.X, p.Y, p.Z);
            if (existing.Any(n => Vector3.Distance(n.transform.position, position) < 0.05f)) continue;
            system.PlaceStructureNode(Recipe(p.Recipe), position, Quaternion.Euler(0, p.Yaw, 0));
            placed.Add((p, position));
        }
        if (placed.Count == 0) yield break;
        // In multiplayer a placed node appears a few frames later: look again (a few times at most) until all are there.
        for (var tries = 0; tries < 10 && placed.Count > 0; tries++)
        {
            yield return tries == 0 ? null : new WaitForSeconds(0.5f);
            var nodes = Nodes();
            foreach (var (data, position) in placed.ToList())
                if (nodes.FirstOrDefault(n => Vector3.Distance(n.transform.position, position) < 0.05f) is { } node)
                {
                    node.SetAddedIngredients(data.Added, true);
                    placed.Remove((data, position));
                }
        }
    }

    // Cancelling a blueprint gives back what was put in, but the game only drops its own items: the printer parts and
    // the laptop (this mod's items) were lost. Whoever cancels it gives them back (the game drops its own items from that
    // player's game too: on a server only the entity is destroyed), once per node.
    static readonly HashSet<int> Refunded = new();

    [HarmonyLib.HarmonyPatch(typeof(StructureCraftingNode), nameof(StructureCraftingNode.CancelStructure))]
    static class CancelPatch
    {
        static void Prefix(StructureCraftingNode __instance)
        {
            try
            {
                if (!__instance || !IsOurs(__instance._recipe) || !Refunded.Add(__instance.GetInstanceID())) return;
                var id = __instance._recipe._id == PrinterRecipeId ? Printers.PartsId : Printers.LaptopId;
                var applied = 0;
                foreach (var link in __instance._craftingIngredientLinks) if (link?.Ingredient != null && link.Ingredient.ItemId == id) applied += link.AppliedCount;
                for (var i = 0; i < applied; i++) Printers.GiveBack(id, __instance.transform.position + Vector3.up * (0.4f + 0.3f * i));
            }
            catch (System.Exception e) { RLog.Error(e); }
        }
    }

    static readonly List<Il2CppSystem.Object> Kept = new();

    static void Pin(GameObject go)
    {
        if (go && go.GetComponent<UnityUtils.PrefabComponentEnabler>() is { } e && e.ComponentsToEnable.Get() is { } list) Kept.Add(list);
    }

    static void OnNodeCreated(StructureCraftingNode node)
    {
        if (!IsOurs(node._recipe)) return;
        Pin(node.gameObject);
        var root = node.transform;
        var bounds = new Bounds(root.position, Vector3.zero);
        foreach (var r in root.GetComponentsInChildren<MeshRenderer>(true))
        {
            bounds.Encapsulate(r.bounds);
            r.gameObject.AddComponent<StructureGhostSwapper>().Enable(false);
        }
        var box = node.GetComponent<BoxCollider>();
        box.center = bounds.center - root.position;
        box.size = bounds.size;
        var locator = root.Find("StructureInteractionObjects/UiLocator");
        if (locator) locator.localPosition = box.center;
    }
}
