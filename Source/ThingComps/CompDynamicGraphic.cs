using System.Buffers;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using CWF.Extensions;

namespace CWF;

[StaticConstructorOnStartup] // silences a false-positive startup warning
public class CompDynamicGraphic : ThingComp {
    private const float BakeCameraHeight = 10f;
    private const byte DyeMinChannel = 200;
    private const int OutlineWidth = 8;
    private const float MaxMapBakeBaseSize = 256f; // cap map item and gizmo base resolution

    private static Camera? _bakeCamera;
    private static IReadOnlyList<Quad> _quads = [];
    private static readonly Dictionary<(Texture2D, Color), Material> Materials = [];
    private static readonly Dictionary<Texture2D, Texture2D?> DyeMasks = [];
    private static readonly Dictionary<Texture2D, Texture2D?> ModuleOutlines = [];
    private static readonly Dictionary<BakedCompositeKey, BakedCompositeEntry> BakedCompositeCache = [];
    private static Game? _cachedGame;
    private static RenderTexture? _bakeTarget;

    private BakedCompositeEntry? _cachedEntry;
    private bool _isDirty = true;
    private bool _useDynamicTextures = true;
    private CompDynamicTraits? _compDynamicTraits;

    private readonly record struct Quad(Texture2D Texture, Color Tint, int X, int Y, int Width, int Height);

    private readonly record struct TextureLayer(Texture2D Texture, Placement Placement, int SortOrder, Color Tint);

    private readonly record struct Placement(Vector2 Offset, float Scale, int Width, int Height);

    private readonly record struct Canvas(int Width, int Height, float ShiftX, float ShiftY) {
        internal float BottomUpShiftY(int fallbackHeight) => Height - fallbackHeight - ShiftY;
    }

    private readonly struct BakedCompositeKey : IEquatable<BakedCompositeKey> {
        private readonly ThingDef _weaponDef;
        private readonly float _bakeScale;
        private readonly TextureLayer[] _layers;
        private readonly int _hashCode;

        internal BakedCompositeKey(ThingDef weaponDef, float bakeScale, TextureLayer[] layers) {
            _weaponDef = weaponDef;
            _bakeScale = bakeScale;
            _layers = layers;

            var hash = new HashCode();
            hash.Add(weaponDef);
            hash.Add(bakeScale);
            foreach (var layer in layers) {
                hash.Add(layer);
            }

            _hashCode = hash.ToHashCode();
        }

        public bool Equals(BakedCompositeKey other) =>
            _hashCode == other._hashCode &&
            ReferenceEquals(_weaponDef, other._weaponDef) &&
            _bakeScale.Equals(other._bakeScale) &&
            _layers.AsSpan().SequenceEqual(other._layers);

        public override bool Equals(object? obj) => obj is BakedCompositeKey other && Equals(other);

        public override int GetHashCode() => _hashCode;
    }

    private sealed class BakedCompositeEntry(
        BakedCompositeKey key,
        Texture2D texture,
        GraphicBakedSingle baseGraphic,
        Graphic graphic) {
        internal BakedCompositeKey Key { get; } = key;
        internal Texture2D Texture { get; } = texture;
        internal Graphic Graphic { get; } = graphic;
        internal int RefCount { get; set; } = 1;

        internal void Dispose() {
            baseGraphic.ReleaseMaterial();
            UnityEngine.Object.Destroy(Texture);
        }
    }

    private sealed class GraphicBakedSingle : Graphic_Single {
        internal GraphicBakedSingle(Texture2D texture, Vector2 drawSize, GraphicData graphicData) {
            data = graphicData;
            color = Color.white;
            colorTwo = Color.white;
            this.drawSize = drawSize;
            mat = new Material(ShaderDatabase.Cutout) {
                name = $"{ShaderDatabase.Cutout.name}_{texture.name}",
                mainTexture = texture,
                color = Color.white
            };
        }

        public override void TryInsertIntoAtlas(TextureAtlasGroup groupKey) { }

        internal void ReleaseMaterial() {
            if (mat == null) return;

            UnityEngine.Object.Destroy(mat);
            mat = null;
        }
    }

    public bool UseDynamicTextures {
        get => _useDynamicTextures;
        set {
            if (_useDynamicTextures == value) return;

            _useDynamicTextures = value;
            if (!value) {
                ReleaseCachedEntry();
            }

            Notify_ThingGraphicDirty(parent);
        }
    }

    public bool UseFullResolutionBake {
        get;
        set {
            if (field == value) return;

            field = value;
            _isDirty = true;
        }
    }

    private CompProperties_DynamicGraphic Props => (CompProperties_DynamicGraphic)props;

    public bool UsesDynamicComposite => UseDynamicTextures && parent.StyleDef?.Graphic == null;

    public override void Initialize(CompProperties properties) {
        base.Initialize(properties);
        _compDynamicTraits = parent.TryGetComp<CompDynamicTraits>();
    }

    public Graphic GetDynamicGraphic() {
        if (!UsesDynamicComposite) {
            return parent.Graphic;
        }

        EnsureCacheForCurrentGame();

        if (!_isDirty && _cachedEntry is { RefCount: > 0 }) {
            return _cachedEntry.Graphic;
        }

        _cachedEntry = ResolveCachedEntry();
        _isDirty = false;

        return _cachedEntry.Graphic;
    }

    public Texture? GetUiIconTexture() {
        if (!UsesDynamicComposite) {
            return null;
        }

        GetDynamicGraphic();
        return _cachedEntry?.Texture;
    }

    public void Notify_GraphicDirty() {
        _isDirty = true;
        Notify_ThingGraphicDirty(parent);
    }

    public static void Notify_ThingGraphicDirty(Thing thing) {
        if (thing.Map != null) { // ground graphic dirty
            thing.Map.mapDrawer.MapMeshDirty(thing.Position, MapMeshFlagDefOf.Things);
        } else if (thing.ParentHolder is Pawn_EquipmentTracker equipmentTracker) { // equipment graphic dirty
            equipmentTracker.pawn.Drawer.renderer.SetAllGraphicsDirty();
        }
    }

    public override void Notify_ColorChanged() {
        base.Notify_ColorChanged();
        Notify_GraphicDirty();
    }

    public override void PostExposeData() {
        base.PostExposeData();
        Scribe_Values.Look(ref _useDynamicTextures, "useDynamicTextures", true);
    }

    public override void PostDestroy(DestroyMode mode, Map previousMap) {
        base.PostDestroy(mode, previousMap);
        ReleaseCachedEntry();
    }

    public override bool DontDrawParent() => UsesDynamicComposite;

    public override void DrawAt(Vector3 drawLoc, bool flip = false) {
        if (!UsesDynamicComposite) return;
        if (parent.def.drawerType != DrawerType.RealtimeOnly && parent.Spawned) return;

        var rotation = flip ? parent.Rotation.Opposite : parent.Rotation;
        GetDynamicGraphic().Draw(drawLoc, rotation, parent);
    }

    public override void PostPrintOnto(SectionLayer layer) {
        if (!UsesDynamicComposite || parent.def.dontPrint) return;

        GetDynamicGraphic().Print(layer, parent, 0f);
    }

    /// <summary>
    /// Finds a weapon-specific graphic override for a given module trait.
    /// </summary>
    public ModuleGraphicData? GetGraphicDataFor(WeaponTraitDef traitDef) {
        if (!traitDef.TryGetModuleDef(out var moduleDef)) {
            return null;
        }

        return AdapterDef.TryGetModuleGraphicOverride(parent.def, moduleDef, out var adapterGraphicData)
            ? adapterGraphicData
            : null;
    }

    public static Texture2D? GetModuleOutline(Texture2D source) {
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(ModuleOutlines, source, out var exists);
        if (!exists) {
            cached = BuildModuleOutline(source);
        }

        return cached;
    }

    #region Helper

    private BakedCompositeEntry ResolveCachedEntry() {
        var originalGraphicData = parent.def.graphicData!;

        var sizeReference = ContentFinder<Texture2D>.Get(originalGraphicData.texPath, false);
        var fallbackWidth = sizeReference?.width ?? 512;
        var fallbackHeight = sizeReference?.height ?? 512;
        var layersToDraw = CollectLayers();
        layersToDraw.Sort((left, right) => left.SortOrder.CompareTo(right.SortOrder));

        var maxBaseDimension = Mathf.Max(fallbackWidth, fallbackHeight);
        var bakeScale = UseFullResolutionBake || maxBaseDimension <= MaxMapBakeBaseSize
            ? 1f
            : MaxMapBakeBaseSize / maxBaseDimension;
        var key = new BakedCompositeKey(parent.def, bakeScale, [.. layersToDraw]);

        if (_cachedEntry is { RefCount: > 0 } existing && existing.Key.Equals(key)) {
            return existing;
        }

        BakedCompositeEntry nextEntry;
        if (BakedCompositeCache.TryGetValue(key, out var cached)) {
            cached.RefCount++;
            nextEntry = cached;
        } else {
            nextEntry = BakeEntry(key, originalGraphicData, fallbackWidth, fallbackHeight, layersToDraw, bakeScale);
            BakedCompositeCache[key] = nextEntry;
        }

        if (_cachedEntry != null) {
            ReleaseEntry(_cachedEntry);
        }

        return nextEntry;
    }

    private BakedCompositeEntry BakeEntry(BakedCompositeKey key, GraphicData originalGraphicData, int fallbackWidth,
        int fallbackHeight, List<TextureLayer> layersToDraw, float bakeScale) {
        var canvas = MeasureCanvas(layersToDraw, fallbackWidth, fallbackHeight);
        var bakedWidth = Mathf.Max(1, Mathf.RoundToInt(canvas.Width * bakeScale));
        var bakedHeight = Mathf.Max(1, Mathf.RoundToInt(canvas.Height * bakeScale));
        var bakeTarget = EnsureBakeTarget(bakedWidth, bakedHeight);
        Bake(layersToDraw, canvas, fallbackHeight, bakeTarget, bakeScale);

        var finalBakedTexture = CreateBakedTexture(bakedWidth, bakedHeight, $"{parent.def.defName}_baked");
        ReadBackInto(bakeTarget, finalBakedTexture);
        ApplyCompositeOutline(finalBakedTexture, bakeScale);

        var drawSizeScaleX = (float)canvas.Width / fallbackWidth;
        var drawSizeScaleY = (float)canvas.Height / fallbackHeight;
        var adjustedDrawSize = new Vector2(
            originalGraphicData.drawSize.x * drawSizeScaleX,
            originalGraphicData.drawSize.y * drawSizeScaleY
        );

        // Keep the original weapon body anchored when the baked canvas expands on only one side.
        var originalCenterDeltaX = canvas.ShiftX + fallbackWidth * 0.5f - canvas.Width * 0.5f;
        var originalCenterDeltaY = canvas.ShiftY + fallbackHeight * 0.5f - canvas.Height * 0.5f;
        var drawOffsetCompensation = new Vector3(
            -originalCenterDeltaX / fallbackWidth * originalGraphicData.drawSize.x,
            0f,
            originalCenterDeltaY / fallbackHeight * originalGraphicData.drawSize.y
        );
        var adjustedGraphicData = CreateAdjustedGraphicData(originalGraphicData, drawOffsetCompensation);
        var graphicSingle = new GraphicBakedSingle(finalBakedTexture, adjustedDrawSize, adjustedGraphicData);
        Graphic graphic = adjustedGraphicData.onGroundRandomRotateAngle > 0.01f
            ? new Graphic_RandomRotated(graphicSingle, adjustedGraphicData.onGroundRandomRotateAngle)
            : graphicSingle;

        return new BakedCompositeEntry(key, finalBakedTexture, graphicSingle, graphic);
    }

    private List<TextureLayer> CollectLayers() {
        var layers = new List<TextureLayer>();
        if (_compDynamicTraits == null) {
            return layers;
        }

        var dyeColor = parent.TryGetComp<CompColorable>()?.ColorDef?.color ?? Color.white;

        foreach (var point in Props.attachmentPoints) {
            var installedTrait = _compDynamicTraits.GetInstalledTraitFor(point.part);
            ModuleGraphicData? graphicToRender = null;

            if (installedTrait != null) {
                graphicToRender = GetGraphicDataFor(installedTrait);
            }

            graphicToRender ??= point.baseTexture;
            if (graphicToRender == null) continue;

            var finalOffset = graphicToRender.offset ?? point.baseTexture?.offset ?? Vector2.zero;
            var finalScale = graphicToRender.scale ?? point.baseTexture?.scale ?? 1f;
            var baseSortOrder = point.layer * 10;

            if (graphicToRender.texturePath.NullOrEmpty()) continue;

            var moduleTexture = ContentFinder<Texture2D>.Get(graphicToRender.texturePath, false);
            if (moduleTexture == null) continue;

            var disableDyeing = installedTrait != null &&
                                installedTrait.TryGetModuleDef(out var moduleDef) &&
                                moduleDef.TraitModule().disableDyeing;
            var layerTint = disableDyeing ? Color.white : dyeColor;
            if (!layerTint.IndistinguishableFrom(Color.white)) EnsureDyeMask(moduleTexture);

            layers.Add(new TextureLayer(moduleTexture,
                new Placement(finalOffset, finalScale, moduleTexture.width, moduleTexture.height), baseSortOrder,
                layerTint));
        }

        return layers;
    }

    private static Canvas MeasureCanvas(List<TextureLayer> layers, int fallbackWidth, int fallbackHeight) {
        var minX = 0f;
        var minY = 0f;
        float maxX = fallbackWidth;
        float maxY = fallbackHeight;

        foreach (var layer in layers) {
            var scaledWidth = layer.Placement.Width * layer.Placement.Scale;
            var scaledHeight = layer.Placement.Height * layer.Placement.Scale;
            var x = layer.Placement.Offset.x;
            var y = fallbackHeight - scaledHeight - layer.Placement.Offset.y;

            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x + scaledWidth > maxX) maxX = x + scaledWidth;
            if (y + scaledHeight > maxY) maxY = y + scaledHeight;
        }

        return new Canvas(Mathf.CeilToInt(maxX - minX), Mathf.CeilToInt(maxY - minY), -minX, -minY);
    }

    private static (int X, int Y, int Width, int Height) PlaceLayer(TextureLayer layer, Canvas canvas,
        float bottomUpShiftY, float bakeScale) => (
        Mathf.RoundToInt((layer.Placement.Offset.x + canvas.ShiftX) * bakeScale),
        Mathf.RoundToInt((layer.Placement.Offset.y + bottomUpShiftY) * bakeScale),
        Mathf.Max(1, Mathf.RoundToInt(layer.Placement.Width * layer.Placement.Scale * bakeScale)),
        Mathf.Max(1, Mathf.RoundToInt(layer.Placement.Height * layer.Placement.Scale * bakeScale))
    );

    private static GraphicData CreateAdjustedGraphicData(GraphicData originalGraphicData,
        Vector3 drawOffsetCompensation) {
        var adjustedGraphicData = new GraphicData();
        adjustedGraphicData.CopyFrom(originalGraphicData);

        var northOffset = Adjust(originalGraphicData.drawOffsetNorth, Rot4.North);
        adjustedGraphicData.drawOffset = northOffset;
        adjustedGraphicData.drawOffsetNorth = northOffset;
        adjustedGraphicData.drawOffsetEast = Adjust(originalGraphicData.drawOffsetEast, Rot4.East);
        adjustedGraphicData.drawOffsetSouth = Adjust(originalGraphicData.drawOffsetSouth, Rot4.South);
        adjustedGraphicData.drawOffsetWest = Adjust(originalGraphicData.drawOffsetWest, Rot4.West);

        return adjustedGraphicData;

        Vector3 Adjust(Vector3? baseOffset, Rot4 rotation) =>
            (baseOffset ?? originalGraphicData.drawOffset) + rotation.AsQuat * drawOffsetCompensation;
    }

    private static RenderTexture EnsureBakeTarget(int width, int height) {
        if (_bakeTarget != null && _bakeTarget.width == width && _bakeTarget.height == height) {
            return _bakeTarget;
        }

        ReleaseBakeTarget();

        _bakeTarget = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
        _bakeTarget.Create();
        return _bakeTarget;
    }

    private static void ReleaseBakeTarget() {
        if (_bakeTarget == null) return;

        _bakeTarget.Release();
        _bakeTarget = null;
    }

    private static Texture2D CreateBakedTexture(int width, int height, string name) =>
        // mipmapped like the game's own textures; skip initial empty GPU upload
        new(width, height, GraphicsFormat.R8G8B8A8_SRGB,
            TextureCreationFlags.MipChain | TextureCreationFlags.DontUploadUponCreate) {
            name = name,
            filterMode = FilterMode.Trilinear,
            anisoLevel = 2,
            wrapMode = TextureWrapMode.Clamp
        };

    private static void EnsureCacheForCurrentGame() {
        var currentGame = Current.Game;
        if (ReferenceEquals(_cachedGame, currentGame)) return;

        ClearBakedCompositeCache();
        _cachedGame = currentGame;
    }

    private static void ClearBakedCompositeCache() {
        foreach (var entry in BakedCompositeCache.Values) {
            entry.RefCount = 0;
            entry.Dispose();
        }

        BakedCompositeCache.Clear();
    }

    private void ReleaseCachedEntry() {
        if (_cachedEntry == null) return;

        ReleaseEntry(_cachedEntry);
        _cachedEntry = null;
        _isDirty = true;
    }

    private static void ReleaseEntry(BakedCompositeEntry entry) {
        if (entry.RefCount <= 0) return;

        entry.RefCount--;
        if (entry.RefCount > 0) return;

        if (BakedCompositeCache.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry)) {
            BakedCompositeCache.Remove(entry.Key);
        }

        entry.Dispose();
    }

    private static void ReadBackInto(RenderTexture source, Texture2D destination) {
        var previous = RenderTexture.active;
        RenderTexture.active = source;

        destination.ReadPixels(new Rect(0f, 0f, source.width, source.height), 0, 0);

        RenderTexture.active = previous;
    }

    private static void EnsureDyeMask(Texture2D source) {
        ref var cached = ref CollectionsMarshal.GetValueRefOrAddDefault(DyeMasks, source, out var exists);
        if (!exists) {
            cached = BuildDyeMask(source);
        }
    }

    // Mod textures are loaded with makeNoLongerReadable, so grab a temporary CPU
    // copy through the game's own blit helper and discard it right after reading pixels.
    private static Color32[] ReadPixels(Texture2D source) {
        if (source.isReadable) return source.GetPixels32();

        var copy = TextureAtlasHelper.MakeReadableTextureInstance(source);
        var pixels = copy.GetPixels32();
        UnityEngine.Object.Destroy(copy);
        return pixels;
    }

    private static Texture2D? BuildDyeMask(Texture2D source) {
        var pixels = ReadPixels(source);
        var pixelCount = pixels.Length;
        var dyeableBuffer = ArrayPool<bool>.Shared.Rent(pixelCount);

        try {
            var dyeable = dyeableBuffer.AsSpan(0, pixelCount);
            var hasDyePixels = false;

            for (var i = 0; i < pixelCount; i++) {
                var pixel = pixels[i];
                var isDyeable = pixel is { a: > 0, r: >= DyeMinChannel, g: >= DyeMinChannel, b: >= DyeMinChannel };

                // Keep the source RGB on every pixel so bilinear filtering of the mask
                // fades smoothly at the boundary; the alpha channel is the actual mask.
                pixels[i] = new Color32(pixel.r, pixel.g, pixel.b, 0);
                dyeable[i] = isDyeable;
                if (isDyeable) hasDyePixels = true;
            }

            if (!hasDyePixels) return null;

            // Expand the mask by one pixel. Hard dark/white borders (and texture
            // compression) otherwise leave a one-pixel un-dyed line at the edge.
            var width = source.width;
            var height = source.height;
            for (var y = 0; y < height; y++) {
                for (var x = 0; x < width; x++) {
                    if (!dyeable[y * width + x]) continue;

                    for (var dy = -1; dy <= 1; dy++) {
                        var ny = y + dy;
                        if (ny < 0 || ny >= height) continue;

                        for (var dx = -1; dx <= 1; dx++) {
                            var nx = x + dx;
                            if (nx < 0 || nx >= width) continue;

                            pixels[ny * width + nx].a = 255;
                        }
                    }
                }
            }

            return CreateTexture(source, pixels, "_dyeMask");
        } finally {
            ArrayPool<bool>.Shared.Return(dyeableBuffer);
        }
    }

    private static void ApplyCompositeOutline(Texture2D texture, float bakeScale) {
        var width = texture.width;
        var height = texture.height;
        var pixels = texture.GetPixels32();
        var pixelCount = pixels.Length;
        var opaqueBuffer = ArrayPool<bool>.Shared.Rent(pixelCount);
        var squaredDistanceBuffer = ArrayPool<float>.Shared.Rent(pixelCount);

        try {
            var opaque = opaqueBuffer.AsSpan(0, pixelCount);
            for (var i = 0; i < pixelCount; i++) {
                opaque[i] = pixels[i].a > 0;
            }

            var outlineWidth = OutlineWidth * bakeScale;
            var squaredDistance = squaredDistanceBuffer.AsSpan(0, pixelCount);
            SquaredDistanceTransform(opaque, width, height, squaredDistance);

            for (var i = 0; i < pixelCount; i++) {
                var a = pixels[i].a / 255f;
                var distance = Mathf.Sqrt(squaredDistance[i]);
                var outlineAlpha = Mathf.Clamp01(outlineWidth + 0.5f - distance);
                var finalAlpha = a + outlineAlpha * (1f - a);

                if (finalAlpha <= 0f) {
                    pixels[i] = default;
                    continue;
                }

                var scale = a / finalAlpha;
                pixels[i] = new Color32(
                    (byte)Mathf.Clamp(pixels[i].r * scale, 0f, 255f),
                    (byte)Mathf.Clamp(pixels[i].g * scale, 0f, 255f),
                    (byte)Mathf.Clamp(pixels[i].b * scale, 0f, 255f),
                    (byte)Mathf.Clamp(finalAlpha * 255f, 0f, 255f)
                );
            }

            texture.SetPixels32(pixels);
            texture.Apply(true, true);
        } finally {
            ArrayPool<float>.Shared.Return(squaredDistanceBuffer);
            ArrayPool<bool>.Shared.Return(opaqueBuffer);
        }
    }

    private static Texture2D? BuildModuleOutline(Texture2D source) {
        var pixels = ReadPixels(source);
        var pixelCount = pixels.Length;
        var opaqueBuffer = ArrayPool<bool>.Shared.Rent(pixelCount);
        var squaredDistanceBuffer = ArrayPool<float>.Shared.Rent(pixelCount);

        try {
            var opaque = opaqueBuffer.AsSpan(0, pixelCount);
            var hasOpaque = false;
            for (var i = 0; i < pixelCount; i++) {
                var isOpaque = pixels[i].a > 0;
                opaque[i] = isOpaque;
                if (isOpaque) hasOpaque = true;
            }

            if (!hasOpaque) return null;

            var squaredDistance = squaredDistanceBuffer.AsSpan(0, pixelCount);
            SquaredDistanceTransform(opaque, source.width, source.height, squaredDistance);

            for (var i = 0; i < pixelCount; i++) {
                var distance = Mathf.Sqrt(squaredDistance[i]);
                var outlineAlpha = Mathf.Clamp01(OutlineWidth + 0.5f - distance);
                pixels[i] = new Color32(0, 0, 0, (byte)Mathf.Clamp(outlineAlpha * 255f, 0f, 255f));
            }

            return CreateTexture(source, pixels, "_slotOutline");
        } finally {
            ArrayPool<float>.Shared.Return(squaredDistanceBuffer);
            ArrayPool<bool>.Shared.Return(opaqueBuffer);
        }
    }

    private static void SquaredDistanceTransform(ReadOnlySpan<bool> mask, int width, int height, Span<float> result) {
        const int stackScratchLimit = 1024;
        var pixelCount = width * height;
        var maxDim = Mathf.Max(width, height);
        var dBuffer = ArrayPool<float>.Shared.Rent(pixelCount);
        int[]? vBuffer = null;
        float[]? zBuffer = null;

        try {
            var d = dBuffer.AsSpan(0, pixelCount);
            var v = maxDim <= stackScratchLimit
                ? stackalloc int[maxDim]
                : (vBuffer = ArrayPool<int>.Shared.Rent(maxDim)).AsSpan(0, maxDim);
            var z = maxDim <= stackScratchLimit
                ? stackalloc float[maxDim + 1]
                : (zBuffer = ArrayPool<float>.Shared.Rent(maxDim + 1)).AsSpan(0, maxDim + 1);

            for (var i = 0; i < pixelCount; i++) {
                result[i] = mask[i] ? 0f : 1e20f;
            }

            for (var y = 0; y < height; y++) {
                DistanceTransform1D(result, y * width, 1, width, d, v, z);
            }

            for (var x = 0; x < width; x++) {
                DistanceTransform1D(d, x, width, height, result, v, z);
            }
        } finally {
            if (zBuffer != null) ArrayPool<float>.Shared.Return(zBuffer);
            if (vBuffer != null) ArrayPool<int>.Shared.Return(vBuffer);
            ArrayPool<float>.Shared.Return(dBuffer);
        }
    }

    private static void DistanceTransform1D(ReadOnlySpan<float> f, int start, int stride, int count, Span<float> d,
        Span<int> v, Span<float> z) {
        var k = 0;
        v[0] = 0;
        z[0] = float.NegativeInfinity;
        z[1] = float.PositiveInfinity;

        for (var q = 1; q < count; q++) {
            var s = (f[start + q * stride] + q * q - (f[start + v[k] * stride] + v[k] * v[k])) /
                    (2f * q - 2f * v[k]);

            while (s <= z[k]) {
                k -= 1;
                s = (f[start + q * stride] + q * q - (f[start + v[k] * stride] + v[k] * v[k])) / (2f * q - 2f * v[k]);
            }

            k += 1;
            v[k] = q;
            z[k] = s;
            z[k + 1] = float.PositiveInfinity;
        }

        k = 0;
        for (var q = 0; q < count; q++) {
            while (z[k + 1] < q) {
                k += 1;
            }

            var dq = q - v[k];
            d[start + q * stride] = dq * dq + f[start + v[k] * stride];
        }
    }

    private static Texture2D CreateTexture(Texture2D source, Color32[] pixels, string suffix) {
        var texture = new Texture2D(source.width, source.height, GraphicsFormat.R8G8B8A8_SRGB,
            TextureCreationFlags.MipChain | TextureCreationFlags.DontUploadUponCreate) {
            name = source.name + suffix,
            filterMode = source.filterMode,
            wrapMode = source.wrapMode,
            anisoLevel = 2
        };
        texture.SetPixels32(pixels);
        texture.Apply(true, true);
        return texture;
    }

    private static void Bake(IReadOnlyList<TextureLayer> layers, Canvas canvas, int fallbackHeight,
        RenderTexture target, float bakeScale) {
        var camera = EnsureBakeCamera();
        var bottomUpShiftY = canvas.BottomUpShiftY(fallbackHeight);

        var quads = new List<Quad>(layers.Count);
        foreach (var layer in layers) {
            var (x, y, width, height) = PlaceLayer(layer, canvas, bottomUpShiftY, bakeScale);
            quads.Add(new Quad(layer.Texture, layer.Tint, x, y, width, height));
        }

        // one world unit per baked pixel
        camera.transform.position = new Vector3(target.width * 0.5f, BakeCameraHeight, target.height * 0.5f);
        camera.orthographicSize = target.height * 0.5f;
        camera.targetTexture = target;

        _quads = quads;
        camera.Render();
        _quads = [];
        camera.targetTexture = null;
    }

    private static Camera EnsureBakeCamera() {
        if (_bakeCamera != null) {
            return _bakeCamera;
        }

        var gameObject = new GameObject("CWF_BakeCamera", typeof(Camera));
        gameObject.SetActive(false);

        var camera = gameObject.GetComponent<Camera>();
        camera.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        camera.orthographic = true;
        camera.cullingMask = 0;
        camera.clearFlags = CameraClearFlags.Color;
        camera.backgroundColor = new Color(0f, 0f, 0f, 0f);
        camera.useOcclusionCulling = false;
        camera.renderingPath = RenderingPath.Forward;
        camera.nearClipPlane = BakeCameraHeight - 5f;
        camera.farClipPlane = BakeCameraHeight + 5f;

        Camera.onPostRender += DrawQuads;

        _bakeCamera = camera;
        return camera;
    }

    private static void DrawQuads(Camera camera) {
        if (!ReferenceEquals(camera, _bakeCamera)) return;

        foreach (var quad in _quads) {
            var center = new Vector3(quad.X + quad.Width * 0.5f, 0f, quad.Y + quad.Height * 0.5f);
            var matrix = Matrix4x4.TRS(center, Quaternion.identity, new Vector3(quad.Width, 1f, quad.Height));

            MaterialFor(quad.Texture, quad.Tint).SetPass(0);
            Graphics.DrawMeshNow(MeshPool.plane10, matrix);
        }
    }

    private static Material MaterialFor(Texture2D texture, Color tint) {
        if (Materials.TryGetValue((texture, tint), out var cached)) {
            return cached;
        }

        var material = new Material(ShaderDatabase.CutoutComplexBlend) {
            mainTexture = texture,
            color = Color.white
        };
        material.SetColor(ShaderPropertyIDs.ColorTwo, tint);

        if (!tint.IndistinguishableFrom(Color.white)
            && DyeMasks.TryGetValue(texture, out var mask)
            && mask != null) {
            material.SetTexture(ShaderPropertyIDs.MaskTex, mask);
        }

        material.SetFloat("_ZTestMode", 8f);
        material.SetFloat("_ZWriteMode", 0f);

        Materials[(texture, tint)] = material;
        return material;
    }

    #endregion
}