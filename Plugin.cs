#nullable enable

using BepInEx;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace SilverpineMods.PlayerCharacterSpriteScaler;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid =
        "salt.silverpine.playercharacterspritescaler";
    public const string PluginName = "Player Character Sprite Scaler";
    public const string PluginVersion = "1.4.0";

    private const float ReferenceHeight = 1080f;
    private const float SafeMargin = 18f;
    private const float MinimumScale = 0.5f;
    private const float MaximumScale = 4f;
    private const int MaximumTextureDimension = 8192;
    private const int LegacyLargeScaleMagic = 0x53505358;
    private const int ReversibleMetadataMagic = 0x53505256;
    private const int ReversibleMetadataVersion = 1;
    private const int MaximumMetadataImageBytes = 256 * 1024 * 1024;
    private const string BackupFolderName =
        "PlayerCharacterSpriteScalerBackups";
    private const float WindowWidth = 370f;
    private const float WindowHeight = 330f;

    private static readonly string[] SmallSpriteFieldNames =
    {
        "smallField",
        "smallNudeField",
        "upField",
        "downField",
        "leftField",
        "rightField"
    };

    private sealed class ExpressionSource
    {
        internal string Name = "";
        internal byte[] Png = Array.Empty<byte>();
    }

    private sealed class ReversibleSpriteState
    {
        internal Vector2 SmallScale = Vector2.one;
        internal Vector2 LargeScale = Vector2.one;
        internal float OriginalDialogUniformScale = 1f;
        internal byte[] SmallPng = Array.Empty<byte>();
        internal byte[] UpPng = Array.Empty<byte>();
        internal byte[] DownPng = Array.Empty<byte>();
        internal byte[] LeftPng = Array.Empty<byte>();
        internal byte[] RightPng = Array.Empty<byte>();
        internal readonly Dictionary<Sex, byte[]> SmallNudePngs = new();
        internal byte[] DialogPng = Array.Empty<byte>();
        internal byte[]? DialogNudePng;
        internal readonly List<ExpressionSource> Expressions = new();
    }

    internal static Plugin? Instance { get; private set; }

    private static readonly Dictionary<
        CustomContentDefinition_PlayerCharacter,
        ReversibleSpriteState> ReversibleStates = new();
    private static readonly Dictionary<CharacterAssetPack, Vector2>
        LegacyLargeScales = new();

    private readonly Dictionary<Transform, Vector3> smallPreviewBaseScales = new();
    private readonly Dictionary<Transform, Vector3> largePreviewBaseScales = new();
    private Rect windowRect = new(
        SafeMargin,
        ReferenceHeight - WindowHeight - SafeMargin,
        WindowWidth,
        WindowHeight);
    private SpriteScaleImGuiHost? imguiHost;
    private Transform? dialogPositionerPreview;
    private float smallScaleX = 1f;
    private float smallScaleY = 1f;
    private float largeScaleX = 1f;
    private float largeScaleY = 1f;
    private bool largeFaceLeft;
    private bool editorOpen;
    private bool windowPositionInitialized;
    private bool renderLogged;
    private int lastScreenWidth;
    private int lastScreenHeight;
    private string status = "Drag this window if it overlaps another control.";

    private void Awake()
    {
        Instance = this;
        new Harmony(PluginGuid).PatchAll();
        Logger.LogInfo($"{PluginName} {PluginVersion} loaded.");
    }

    private void Update()
    {
        if (!editorOpen)
            return;
        FindSmallPreviewTransforms();
        ApplyPreviewScale();
    }

    internal void DrawImGui()
    {
        if (!editorOpen)
            return;

        GUI.enabled = true;
        GUI.color = Color.white;
        GUI.backgroundColor = Color.white;
        GUI.depth = -10000;

        float guiScale = Mathf.Clamp(
            Screen.height / ReferenceHeight,
            0.75f,
            2f);
        float logicalWidth = Screen.width / guiScale;
        float logicalHeight = Screen.height / guiScale;

        if (!windowPositionInitialized ||
            lastScreenWidth != Screen.width ||
            lastScreenHeight != Screen.height)
        {
            windowRect.x = SafeMargin;
            windowRect.y = logicalHeight - WindowHeight - SafeMargin;
            windowPositionInitialized = true;
            lastScreenWidth = Screen.width;
            lastScreenHeight = Screen.height;
        }

        if (!renderLogged)
        {
            renderLogged = true;
            Logger.LogInfo(
                $"Rendering resolution-aware IMGUI at {Screen.width}x" +
                $"{Screen.height} (scale {guiScale:0.###}).");
        }

        Matrix4x4 previousMatrix = GUI.matrix;
        GUI.matrix = Matrix4x4.Scale(
            new Vector3(guiScale, guiScale, 1f));

        windowRect = GUI.Window(
            GetInstanceID(),
            windowRect,
            DrawScaleWindow,
            "Player Sprite Scale & Facing");
        windowRect.x = Mathf.Clamp(
            windowRect.x,
            0f,
            Mathf.Max(0f, logicalWidth - windowRect.width));
        windowRect.y = Mathf.Clamp(
            windowRect.y,
            0f,
            Mathf.Max(0f, logicalHeight - windowRect.height));
        GUI.matrix = previousMatrix;
    }

    private void DrawScaleWindow(int windowId)
    {
        GUILayout.Label("SMALL WORLD ART — idle, nude, and directions");
        DrawScaleSlider("Small X", ref smallScaleX);
        DrawScaleSlider("Small Y", ref smallScaleY);
        GUILayout.Label("LARGE DIALOG ART — preview in Set Offset screen");
        DrawScaleSlider("Large X", ref largeScaleX);
        DrawScaleSlider("Large Y", ref largeScaleY);
        DrawLargeFacingToggle();

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Reset all 1:1", GUILayout.Width(105f)))
        {
            smallScaleX = 1f;
            smallScaleY = 1f;
            largeScaleX = 1f;
            largeScaleY = 1f;
            largeFaceLeft = false;
            status = "Reset to pristine source art; save to apply.";
            ApplyPreviewScale();
        }
        GUILayout.Label(GetSmallDimensionSummary());
        GUILayout.EndHorizontal();
        GUILayout.Label(
            $"Large display: {largeScaleX:0.00}x X, " +
            $"{largeScaleY:0.00}x Y, orientation " +
            $"{(largeFaceLeft ? "flipped" : "current")} (anchor preserved)");
        GUILayout.Label(status, GUI.skin.box);
        GUI.DragWindow(new Rect(0f, 0f, windowRect.width, 25f));
    }

    private void DrawScaleSlider(string label, ref float value)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, GUILayout.Width(58f));
        float changed = GUILayout.HorizontalSlider(
            value,
            MinimumScale,
            MaximumScale,
            GUILayout.Width(235f));
        GUILayout.Label($"{changed:0.00}x", GUILayout.Width(55f));
        GUILayout.EndHorizontal();

        if (Mathf.Approximately(changed, value))
            return;
        value = changed;
        status = "Preview updated. Save to bake into the portable .silc.";
        ApplyPreviewScale();
    }

    private void DrawLargeFacingToggle()
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label("Facing", GUILayout.Width(58f));
        bool faceRight = GUILayout.Toggle(
            !largeFaceLeft,
            "Keep current",
            GUI.skin.button,
            GUILayout.Width(118f));
        bool faceLeft = GUILayout.Toggle(
            largeFaceLeft,
            "Flip left/right",
            GUI.skin.button,
            GUILayout.Width(118f));
        GUILayout.EndHorizontal();

        bool changed = faceLeft && !largeFaceLeft
            ? true
            : faceRight && largeFaceLeft
                ? false
                : largeFaceLeft;
        if (changed == largeFaceLeft)
            return;
        largeFaceLeft = changed;
        status = "Facing preview updated. Save to mirror the large art.";
        ApplyPreviewScale();
    }

    internal void OnEditorOpened(
        CustomPlayerCharacterDefinitionEditorUI editor)
    {
        try
        {
            editorOpen = true;
            AttachImGuiHost(editor);
            smallPreviewBaseScales.Clear();
            largePreviewBaseScales.Clear();
            smallScaleX = 1f;
            smallScaleY = 1f;
            largeScaleX = 1f;
            largeScaleY = 1f;
            largeFaceLeft = false;
            status = "Drag this window if it overlaps another control.";
            windowPositionInitialized = false;
            renderLogged = false;
            FindSmallPreviewTransforms();
            ApplyPreviewScale();
            Logger.LogInfo(
                $"IMGUI scale controls opened for '{editor.gameObject.name}'.");
        }
        catch (Exception exception)
        {
            editorOpen = false;
            Logger.LogError(
                "Failed to open the sprite scale controls:\n" + exception);
        }
    }

    internal void OnEditorFieldsLoaded(
        CustomPlayerCharacterDefinitionEditorUI editor,
        CustomContentDefinition_PlayerCharacter definition)
    {
        try
        {
            ReversibleSpriteState state = GetOrCaptureState(definition);
            smallScaleX = state.SmallScale.x;
            smallScaleY = state.SmallScale.y;
            largeScaleX = state.LargeScale.x;
            largeScaleY = state.LargeScale.y;
            largeFaceLeft = false;
            RestoreOriginalsIntoEditor(editor, definition, state);
            smallPreviewBaseScales.Clear();
            FindSmallPreviewTransforms();
            ApplyPreviewScale();
            status = "Restored pristine source art and saved scale settings.";
            Logger.LogInfo(
                "Restored reversible source sprites for character editing.");
        }
        catch (Exception exception)
        {
            Logger.LogError(
                "Failed to restore reversible source sprites:\n" + exception);
        }
    }

    internal void OnEditorClosed()
    {
        try
        {
            RestorePreviewScales(smallPreviewBaseScales);
            RestorePreviewScales(largePreviewBaseScales);
            smallPreviewBaseScales.Clear();
            largePreviewBaseScales.Clear();
            dialogPositionerPreview = null;
            editorOpen = false;
            if (imguiHost != null)
                imguiHost.enabled = false;
        }
        catch (Exception exception)
        {
            editorOpen = false;
            Logger.LogError(
                "Failed to close the sprite scale controls:\n" + exception);
        }
    }

    private void AttachImGuiHost(
        CustomPlayerCharacterDefinitionEditorUI editor)
    {
        imguiHost = editor.GetComponent<SpriteScaleImGuiHost>();
        if (imguiHost == null)
            imguiHost = editor.gameObject.AddComponent<SpriteScaleImGuiHost>();
        imguiHost.Attach(this);
        imguiHost.enabled = true;
    }

    private void FindSmallPreviewTransforms()
    {
        CustomPlayerCharacterDefinitionEditorUI editor =
            CustomPlayerCharacterDefinitionEditorUI.Instance;
        if (editor == null)
            return;

        Traverse fields = Traverse.Create(editor);
        foreach (string fieldName in SmallSpriteFieldNames)
        {
            SpriteSelectionField field = fields
                .Field(fieldName)
                .GetValue<SpriteSelectionField>();
            if (field != null)
            {
                RememberPreviewTransform(
                    smallPreviewBaseScales,
                    field.transform.Find("Sprite"));
            }
        }

        ImageAnimator animator = editor.GetComponentInChildren<ImageAnimator>(true);
        if (animator != null)
        {
            RememberPreviewTransform(
                smallPreviewBaseScales,
                animator.transform);
        }
    }

    internal void OnDialogPositionerOpened(DialogSpriteOffsetUI positioner)
    {
        DraggableImage draggableImage = Traverse.Create(positioner)
            .Field("draggableImage")
            .GetValue<DraggableImage>();
        if (draggableImage == null)
            return;

        RestorePreviewScales(largePreviewBaseScales);
        largePreviewBaseScales.Clear();
        dialogPositionerPreview = draggableImage.transform;
        RememberPreviewTransform(
            largePreviewBaseScales,
            dialogPositionerPreview);
        ApplyPreviewScale();
    }

    internal void BeforeDialogPositionerUpdate()
    {
        if (dialogPositionerPreview != null &&
            largePreviewBaseScales.TryGetValue(
                dialogPositionerPreview,
                out Vector3 baseScale))
        {
            dialogPositionerPreview.localScale = baseScale;
        }
    }

    internal void AfterDialogPositionerUpdate()
    {
        if (dialogPositionerPreview == null)
            return;
        largePreviewBaseScales[dialogPositionerPreview] =
            dialogPositionerPreview.localScale;
        ApplyPreviewScale(
            largePreviewBaseScales,
            new Vector3(
                largeScaleX * (largeFaceLeft ? -1f : 1f),
                largeScaleY,
                1f));
    }

    internal void OnDialogPositionerClosing()
    {
        RestorePreviewScales(largePreviewBaseScales);
        largePreviewBaseScales.Clear();
        dialogPositionerPreview = null;
    }

    private static void RememberPreviewTransform(
        IDictionary<Transform, Vector3> targets,
        Transform? target)
    {
        if (target != null && !targets.ContainsKey(target))
            targets.Add(target, target.localScale);
    }

    private void ApplyPreviewScale()
    {
        ApplyPreviewScale(
            smallPreviewBaseScales,
            new Vector3(smallScaleX, smallScaleY, 1f));
        ApplyPreviewScale(
            largePreviewBaseScales,
            new Vector3(
                largeScaleX * (largeFaceLeft ? -1f : 1f),
                largeScaleY,
                1f));
    }

    private static void ApplyPreviewScale(
        IDictionary<Transform, Vector3> targets,
        Vector3 multiplier)
    {
        foreach (KeyValuePair<Transform, Vector3> entry in targets.ToArray())
        {
            if (entry.Key != null)
                entry.Key.localScale = Vector3.Scale(entry.Value, multiplier);
        }
    }

    private static void RestorePreviewScales(
        IDictionary<Transform, Vector3> targets)
    {
        foreach (KeyValuePair<Transform, Vector3> entry in targets.ToArray())
        {
            if (entry.Key != null)
                entry.Key.localScale = entry.Value;
        }
    }

    private string GetSmallDimensionSummary()
    {
        Sprite? sprite = GetEditorSprite("smallField") ??
            GetEditorSprite("downField");
        if (sprite == null)
            return "Load small art to see output size.";
        int width = Mathf.RoundToInt(sprite.rect.width);
        int height = Mathf.RoundToInt(sprite.rect.height);
        return $"Small: {width}x{height} -> " +
            $"{ScaleDimension(width, smallScaleX, 1)}x" +
            $"{ScaleDimension(height, smallScaleY, 16)}px";
    }

    private static Sprite? GetEditorSprite(string fieldName)
    {
        CustomPlayerCharacterDefinitionEditorUI editor =
            CustomPlayerCharacterDefinitionEditorUI.Instance;
        if (editor == null)
            return null;
        SpriteSelectionField field = Traverse.Create(editor)
            .Field(fieldName)
            .GetValue<SpriteSelectionField>();
        return field != null ? field.GetSprite() : null;
    }

    internal void PreparePortableSave(
        CustomContentDefinition_PlayerCharacter definition)
    {
        if (!editorOpen)
            return;

        if (largeFaceLeft)
            FlipLargeSprites(definition);

        var state = CaptureState(
            definition,
            new Vector2(smallScaleX, smallScaleY),
            new Vector2(largeScaleX, largeScaleY));
        ReversibleStates[definition] = state;

        BakeSmallSprites(definition);
        BakeLargeSpritesForVanilla(definition, state);
        Logger.LogInfo(
            $"Prepared portable baked sprites for " +
            $"'{definition.customContentName}.silc'.");
    }

    internal void WriteReversibleSidecar(SILCFile silcFile)
    {
        if (!editorOpen)
            return;
        CustomContentDefinition? definition = Traverse.Create(silcFile)
            .Field("definition")
            .GetValue<CustomContentDefinition>();
        if (definition is not CustomContentDefinition_PlayerCharacter character ||
            !ReversibleStates.ContainsKey(character))
        {
            return;
        }

        string backupPath = GetBackupPath(character.customContentName);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            WriteReversibleMetadata(character, writer);
        File.WriteAllBytes(backupPath, stream.ToArray());
        Logger.LogInfo(
            $"Wrote reversible sprite backup to '{backupPath}'.");
    }

    private static string GetBackupPath(string customContentName)
    {
        return Path.Combine(
            Application.persistentDataPath,
            "Definitions",
            BackupFolderName,
            $"PlayerCharacter_{customContentName}.scaler-backup.silc");
    }

    private void BakeSmallSprites(
        CustomContentDefinition_PlayerCharacter definition)
    {
        var cache = new Dictionary<Sprite, Sprite>();
        definition.assets.smallSprite = ScaleSmallSprite(
            definition.assets.smallSprite, "SmallSprite_Scaled", cache);
        definition.assets.upSprite = ScaleSmallSprite(
            definition.assets.upSprite, "UpSprite_Scaled", cache);
        definition.assets.downSprite = ScaleSmallSprite(
            definition.assets.downSprite, "DownSprite_Scaled", cache);
        definition.assets.leftSprite = ScaleSmallSprite(
            definition.assets.leftSprite, "LeftSprite_Scaled", cache);
        definition.assets.rightSprite = ScaleSmallSprite(
            definition.assets.rightSprite, "RightSprite_Scaled", cache);
        foreach (Sex sex in definition.smallNudeSprites.Keys.ToArray())
        {
            definition.smallNudeSprites[sex] = ScaleSmallSprite(
                definition.smallNudeSprites[sex],
                "SmallNudeSprite_" + sex + "_Scaled",
                cache);
        }
    }

    private Sprite ScaleSmallSprite(
        Sprite source,
        string outputName,
        IDictionary<Sprite, Sprite> cache)
    {
        if (cache.TryGetValue(source, out Sprite existing))
            return existing;
        int width = ScaleDimension(
            Mathf.RoundToInt(source.rect.width),
            smallScaleX,
            1);
        int height = ScaleDimension(
            Mathf.RoundToInt(source.rect.height),
            smallScaleY,
            16);
        Sprite output = ResizeSprite(
            source,
            outputName,
            width,
            height,
            FilterMode.Point,
            new Vector2(0.5f, 16f / height));
        cache.Add(source, output);
        return output;
    }

    private void BakeLargeSpritesForVanilla(
        CustomContentDefinition_PlayerCharacter definition,
        ReversibleSpriteState state)
    {
        float horizontalCorrection = state.LargeScale.x / state.LargeScale.y;
        float pivotX = GetDialogPivotX();
        if (!Mathf.Approximately(horizontalCorrection, 1f))
        {
            definition.assets.dialogSprite = ScaleHorizontalInPlace(
                definition.assets.dialogSprite,
                "DialogSprite",
                horizontalCorrection,
                pivotX);
            if (definition.dialogNudeSprite != null)
            {
                definition.dialogNudeSprite = ScaleHorizontalInPlace(
                    definition.dialogNudeSprite,
                    "DialogNudeSprite",
                    horizontalCorrection,
                    pivotX);
            }
            for (int index = 0;
                index < definition.assets.expressionSprites.Count;
                index++)
            {
                Sprite expression = definition.assets.expressionSprites[index];
                definition.assets.expressionSprites[index] =
                    ScaleHorizontalInPlace(
                        expression,
                        expression.name,
                        horizontalCorrection,
                        pivotX);
            }
        }

        // Vanilla already scales the shared player Image uniformly around its
        // RectTransform pivot. Encoding Y here preserves that exact anchor.
        // The fixed-canvas X/Y correction above makes total X equal requested X.
        definition.assets.dialogSpriteScale =
            state.OriginalDialogUniformScale * state.LargeScale.y;
    }

    private static void FlipLargeSprites(
        CustomContentDefinition_PlayerCharacter definition)
    {
        const float pivotX = 0.5f;
        definition.assets.dialogSprite = ScaleHorizontalInPlace(
            definition.assets.dialogSprite,
            "DialogSprite",
            -1f,
            pivotX);
        if (definition.dialogNudeSprite != null)
        {
            definition.dialogNudeSprite = ScaleHorizontalInPlace(
                definition.dialogNudeSprite,
                "DialogNudeSprite",
                -1f,
                pivotX);
        }
        for (int index = 0;
            index < definition.assets.expressionSprites.Count;
            index++)
        {
            Sprite expression = definition.assets.expressionSprites[index];
            definition.assets.expressionSprites[index] =
                ScaleHorizontalInPlace(
                    expression,
                    expression.name,
                    -1f,
                    pivotX);
        }
    }

    private static float GetDialogPivotX()
    {
        if (DialogBox.Instance == null)
            return 0.5f;
        Image playerImage = Traverse.Create(DialogBox.Instance)
            .Field("playerImage")
            .GetValue<Image>();
        return playerImage != null
            ? Mathf.Clamp01(playerImage.rectTransform.pivot.x)
            : 0.5f;
    }

    private static Sprite ScaleHorizontalInPlace(
        Sprite source,
        string outputName,
        float horizontalScale,
        float pivotX)
    {
        Color32[] sourcePixels = ReadSpritePixels(
            source,
            out int width,
            out int height);
        var outputPixels = new Color32[width * height];
        float anchor = pivotX * (width - 1);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float sourceX = anchor + (x - anchor) / horizontalScale;
                if (sourceX < 0f || sourceX > width - 1)
                {
                    outputPixels[y * width + x] = new Color32(0, 0, 0, 0);
                    continue;
                }
                int x0 = Mathf.Clamp(Mathf.FloorToInt(sourceX), 0, width - 1);
                int x1 = Mathf.Min(x0 + 1, width - 1);
                float amount = sourceX - x0;
                outputPixels[y * width + x] = Color.Lerp(
                    sourcePixels[y * width + x0],
                    sourcePixels[y * width + x1],
                    amount);
            }
        }

        return CreateRegisteredSprite(
            outputPixels,
            width,
            height,
            outputName,
            FilterMode.Bilinear,
            new Vector2(0.5f, 0.5f));
    }

    private static Sprite ResizeSprite(
        Sprite source,
        string outputName,
        int outputWidth,
        int outputHeight,
        FilterMode filterMode,
        Vector2 pivot)
    {
        Color32[] sourcePixels = ReadSpritePixels(
            source,
            out int sourceWidth,
            out int sourceHeight);
        var outputPixels = new Color32[outputWidth * outputHeight];
        for (int y = 0; y < outputHeight; y++)
        {
            int sourceY = Mathf.Min(
                sourceHeight - 1,
                Mathf.FloorToInt((y + 0.5f) * sourceHeight / outputHeight));
            for (int x = 0; x < outputWidth; x++)
            {
                int sourceX = Mathf.Min(
                    sourceWidth - 1,
                    Mathf.FloorToInt((x + 0.5f) * sourceWidth / outputWidth));
                outputPixels[y * outputWidth + x] =
                    sourcePixels[sourceY * sourceWidth + sourceX];
            }
        }
        return CreateRegisteredSprite(
            outputPixels,
            outputWidth,
            outputHeight,
            outputName,
            filterMode,
            pivot);
    }

    private static Sprite CreateRegisteredSprite(
        Color32[] pixels,
        int width,
        int height,
        string name,
        FilterMode filterMode,
        Vector2 pivot)
    {
        var texture = new Texture2D(width, height, TextureFormat.RGBA32, false)
        {
            filterMode = filterMode,
            wrapMode = TextureWrapMode.Clamp,
            name = name + "_Texture"
        };
        texture.SetPixels32(pixels);
        texture.Apply(false, false);
        Sprite sprite = Sprite.Create(
            texture,
            new Rect(0f, 0f, width, height),
            pivot,
            32f);
        return CustomPlayerCharacterDefinitionSpriteLoader.RegisterExternal(
            sprite,
            name);
    }

    private static Color32[] ReadSpritePixels(
        Sprite sprite,
        out int width,
        out int height)
    {
        Color32[] texturePixels = ReadTexturePixels(sprite.texture);
        Rect rect = sprite.rect;
        int startX = Mathf.RoundToInt(rect.x);
        int startY = Mathf.RoundToInt(rect.y);
        width = Mathf.RoundToInt(rect.width);
        height = Mathf.RoundToInt(rect.height);
        var result = new Color32[width * height];
        for (int y = 0; y < height; y++)
        {
            Array.Copy(
                texturePixels,
                (startY + y) * sprite.texture.width + startX,
                result,
                y * width,
                width);
        }
        return result;
    }

    private static Color32[] ReadTexturePixels(Texture2D source)
    {
        if (source.isReadable)
            return source.GetPixels32();

        RenderTexture previous = RenderTexture.active;
        RenderTexture temporary = RenderTexture.GetTemporary(
            source.width,
            source.height,
            0,
            RenderTextureFormat.ARGB32,
            RenderTextureReadWrite.Default);
        try
        {
            temporary.filterMode = FilterMode.Point;
            Graphics.Blit(source, temporary);
            RenderTexture.active = temporary;
            var readable = new Texture2D(
                source.width,
                source.height,
                TextureFormat.RGBA32,
                false);
            try
            {
                readable.ReadPixels(
                    new Rect(0f, 0f, source.width, source.height),
                    0,
                    0);
                readable.Apply(false, false);
                return readable.GetPixels32();
            }
            finally
            {
                UnityEngine.Object.Destroy(readable);
            }
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(temporary);
        }
    }

    private static int ScaleDimension(int source, float scale, int minimum)
    {
        return Mathf.Clamp(
            Mathf.RoundToInt(source * scale),
            minimum,
            MaximumTextureDimension);
    }

    private static ReversibleSpriteState CaptureState(
        CustomContentDefinition_PlayerCharacter definition,
        Vector2 smallScale,
        Vector2 largeScale)
    {
        var state = new ReversibleSpriteState
        {
            SmallScale = smallScale,
            LargeScale = largeScale,
            OriginalDialogUniformScale = definition.assets.dialogSpriteScale,
            SmallPng = EncodeSprite(definition.assets.smallSprite),
            UpPng = EncodeSprite(definition.assets.upSprite),
            DownPng = EncodeSprite(definition.assets.downSprite),
            LeftPng = EncodeSprite(definition.assets.leftSprite),
            RightPng = EncodeSprite(definition.assets.rightSprite),
            DialogPng = EncodeSprite(definition.assets.dialogSprite),
            DialogNudePng = definition.dialogNudeSprite != null
                ? EncodeSprite(definition.dialogNudeSprite)
                : null
        };
        foreach (KeyValuePair<Sex, Sprite> entry in definition.smallNudeSprites)
            state.SmallNudePngs[entry.Key] = EncodeSprite(entry.Value);
        foreach (Sprite expression in definition.assets.expressionSprites)
        {
            state.Expressions.Add(new ExpressionSource
            {
                Name = expression.name,
                Png = EncodeSprite(expression)
            });
        }
        return state;
    }

    private static byte[] EncodeSprite(Sprite sprite)
    {
        if (sprite == null || sprite.texture == null)
            throw new InvalidOperationException("Cannot preserve a missing sprite.");
        return sprite.texture.EncodeToPNG();
    }

    private static ReversibleSpriteState GetOrCaptureState(
        CustomContentDefinition_PlayerCharacter definition)
    {
        if (ReversibleStates.TryGetValue(definition, out ReversibleSpriteState state))
            return state;
        if (TryLoadSidecar(definition, out state))
            return state;
        Vector2 legacyScale = LegacyLargeScales.TryGetValue(
            definition.assets,
            out Vector2 storedLegacyScale)
            ? storedLegacyScale
            : Vector2.one;
        state = CaptureState(definition, Vector2.one, legacyScale);
        ReversibleStates[definition] = state;
        return state;
    }

    private static bool TryLoadSidecar(
        CustomContentDefinition_PlayerCharacter definition,
        out ReversibleSpriteState state)
    {
        state = null!;
        if (string.IsNullOrEmpty(definition.customContentName))
            return false;
        string backupPath = GetBackupPath(definition.customContentName);
        if (!File.Exists(backupPath))
            return false;
        try
        {
            using var stream = new FileStream(
                backupPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            using var reader = new BinaryReader(stream);
            ReadReversibleMetadata(definition, reader);
            if (!ReversibleStates.TryGetValue(definition, out state))
                return false;
            Instance?.Logger.LogInfo(
                $"Loaded reversible sprite backup from '{backupPath}'.");
            return true;
        }
        catch (Exception exception)
        {
            Instance?.Logger.LogError(
                $"Failed reading reversible sprite backup '{backupPath}':\n" +
                exception);
            return false;
        }
    }

    private static void RestoreOriginalsIntoEditor(
        CustomPlayerCharacterDefinitionEditorUI editor,
        CustomContentDefinition_PlayerCharacter definition,
        ReversibleSpriteState state)
    {
        Traverse fields = Traverse.Create(editor);
        Sprite small = LoadSprite(state.SmallPng, FilterMode.Point, true, "SmallSource");
        Sprite up = LoadSprite(state.UpPng, FilterMode.Point, true, "UpSource");
        Sprite down = LoadSprite(state.DownPng, FilterMode.Point, true, "DownSource");
        Sprite left = LoadSprite(state.LeftPng, FilterMode.Point, true, "LeftSource");
        Sprite right = LoadSprite(state.RightPng, FilterMode.Point, true, "RightSource");
        SetEditorSprite(fields, "smallField", small);
        SetEditorSprite(fields, "upField", up);
        SetEditorSprite(fields, "downField", down);
        SetEditorSprite(fields, "leftField", left);
        SetEditorSprite(fields, "rightField", right);

        Sex selectedSex = definition.allowedSexes[0];
        if (state.SmallNudePngs.TryGetValue(selectedSex, out byte[] nudeSmallPng))
        {
            SetEditorSprite(
                fields,
                "smallNudeField",
                LoadSprite(
                    nudeSmallPng,
                    FilterMode.Point,
                    true,
                    "SmallNudeSource_" + selectedSex));
        }

        SetEditorSprite(
            fields,
            "dialogField",
            LoadSprite(state.DialogPng, FilterMode.Bilinear, false, "DialogSource"));
        SpriteSelectionField dialogNudeField = fields
            .Field("dialogNudeField")
            .GetValue<SpriteSelectionField>();
        if (state.DialogNudePng != null)
        {
            dialogNudeField.SetSprite(LoadSprite(
                state.DialogNudePng,
                FilterMode.Bilinear,
                false,
                "DialogNudeSource"));
        }
        else
        {
            dialogNudeField.ClearSprite();
        }

        var expressions = state.Expressions
            .Select(expression => LoadSprite(
                expression.Png,
                FilterMode.Bilinear,
                false,
                expression.Name))
            .ToList();
        fields.Field("expressionSprites").SetValue(expressions);
        fields.Field("dialogSpriteScale")
            .SetValue(state.OriginalDialogUniformScale);

        ImageAnimator animator = editor.GetComponentInChildren<ImageAnimator>(true);
        if (animator != null)
        {
            animator.sprites = new[] { down, left, up, right };
            animator.ResetAnimation();
        }
    }

    private static void SetEditorSprite(
        Traverse fields,
        string fieldName,
        Sprite sprite)
    {
        SpriteSelectionField field = fields
            .Field(fieldName)
            .GetValue<SpriteSelectionField>();
        field.SetSprite(sprite);
    }

    private static Sprite LoadSprite(
        byte[] png,
        FilterMode filterMode,
        bool consistentPivot,
        string name)
    {
        return CustomPlayerCharacterDefinitionSpriteLoader.GetSpriteFromPNG(
            png,
            filterMode,
            consistentPivot,
            name);
    }

    internal static void WriteReversibleMetadata(
        CustomContentDefinition_PlayerCharacter definition,
        BinaryWriter writer)
    {
        if (!ReversibleStates.TryGetValue(definition, out ReversibleSpriteState state))
            return;

        writer.Write(ReversibleMetadataMagic);
        writer.Write(ReversibleMetadataVersion);
        writer.Write(state.SmallScale.x);
        writer.Write(state.SmallScale.y);
        writer.Write(state.LargeScale.x);
        writer.Write(state.LargeScale.y);
        writer.Write(state.OriginalDialogUniformScale);
        WriteBytes(writer, state.SmallPng);
        WriteBytes(writer, state.UpPng);
        WriteBytes(writer, state.DownPng);
        WriteBytes(writer, state.LeftPng);
        WriteBytes(writer, state.RightPng);
        writer.Write(state.SmallNudePngs.Count);
        foreach (KeyValuePair<Sex, byte[]> entry in state.SmallNudePngs)
        {
            writer.Write((int)entry.Key);
            WriteBytes(writer, entry.Value);
        }
        WriteBytes(writer, state.DialogPng);
        writer.Write(state.DialogNudePng != null);
        if (state.DialogNudePng != null)
            WriteBytes(writer, state.DialogNudePng);
        writer.Write(state.Expressions.Count);
        foreach (ExpressionSource expression in state.Expressions)
        {
            writer.Write(expression.Name);
            WriteBytes(writer, expression.Png);
        }
    }

    internal static void ReadReversibleMetadata(
        CustomContentDefinition_PlayerCharacter definition,
        BinaryReader reader)
    {
        bool canSeek = reader.BaseStream.CanSeek;
        long start = 0L;
        try
        {
            if (canSeek)
            {
                start = reader.BaseStream.Position;
                if (reader.BaseStream.Length - start < 8)
                    return;
            }

            if (reader.ReadInt32() != ReversibleMetadataMagic)
            {
                if (canSeek)
                    reader.BaseStream.Position = start;
                return;
            }
            int version = reader.ReadInt32();
            if (version != ReversibleMetadataVersion)
                throw new InvalidDataException(
                    $"Unsupported reversible sprite metadata version {version}.");

            var state = new ReversibleSpriteState
            {
                SmallScale = ReadScale(reader),
                LargeScale = ReadScale(reader),
                OriginalDialogUniformScale = reader.ReadSingle(),
                SmallPng = ReadBytes(reader),
                UpPng = ReadBytes(reader),
                DownPng = ReadBytes(reader),
                LeftPng = ReadBytes(reader),
                RightPng = ReadBytes(reader)
            };
            int nudeCount = ReadCount(reader, Enum.GetValues(typeof(Sex)).Length);
            for (int index = 0; index < nudeCount; index++)
                state.SmallNudePngs[(Sex)reader.ReadInt32()] = ReadBytes(reader);
            state.DialogPng = ReadBytes(reader);
            if (reader.ReadBoolean())
                state.DialogNudePng = ReadBytes(reader);
            int expressionCount = ReadCount(reader, 16);
            for (int index = 0; index < expressionCount; index++)
            {
                state.Expressions.Add(new ExpressionSource
                {
                    Name = reader.ReadString(),
                    Png = ReadBytes(reader)
                });
            }
            ReversibleStates[definition] = state;
        }
        catch (EndOfStreamException)
        {
            // Normal for unmodified SILCs and for v1.2.1+ definition streams.
            if (canSeek)
                reader.BaseStream.Position = start;
        }
        catch (Exception exception)
        {
            Instance?.Logger.LogError(
                "Failed reading reversible sprite metadata; using baked art:\n" +
                exception);
            if (canSeek)
                reader.BaseStream.Position = start;
        }
    }

    internal static void ReadLegacyLargeScale(
        CharacterAssetPack assetPack,
        BinaryReader reader)
    {
        if (reader.BaseStream.Length - reader.BaseStream.Position < 12)
            return;
        long start = reader.BaseStream.Position;
        if (reader.ReadInt32() == LegacyLargeScaleMagic)
            LegacyLargeScales[assetPack] = ReadScale(reader);
        else
            reader.BaseStream.Position = start;
    }

    private static Vector2 ReadScale(BinaryReader reader)
    {
        return new Vector2(
            Mathf.Clamp(reader.ReadSingle(), MinimumScale, MaximumScale),
            Mathf.Clamp(reader.ReadSingle(), MinimumScale, MaximumScale));
    }

    private static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] ReadBytes(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > MaximumMetadataImageBytes)
        {
            throw new InvalidDataException(
                $"Invalid reversible sprite image length: {length}.");
        }
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException();
        return bytes;
    }

    private static int ReadCount(BinaryReader reader, int maximum)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > maximum)
            throw new InvalidDataException($"Invalid metadata item count: {count}.");
        return count;
    }
}

internal sealed class SpriteScaleImGuiHost : MonoBehaviour
{
    private Plugin? owner;

    internal void Attach(Plugin plugin) => owner = plugin;

    public void OnGUI() => owner?.DrawImGui();
}

[HarmonyPatch(typeof(SILCFile), nameof(SILCFile.SaveToDefinitionsFolder))]
internal static class SilcSavePatch
{
    private static void Prefix(SILCFile __instance)
    {
        CustomContentDefinition? definition = Traverse.Create(__instance)
            .Field("definition")
            .GetValue<CustomContentDefinition>();
        if (definition is CustomContentDefinition_PlayerCharacter character)
        {
            Plugin.Instance?.PreparePortableSave(character);
            Plugin.Instance?.WriteReversibleSidecar(__instance);
        }
    }
}

[HarmonyPatch(
    typeof(CustomContentDefinition_PlayerCharacter),
    nameof(CustomContentDefinition_PlayerCharacter.Deserialize))]
internal static class LegacyInnerMetadataDeserializePatch
{
    private static void Postfix(
        CustomContentDefinition_PlayerCharacter __instance,
        BinaryReader binaryReader)
    {
        Plugin.ReadReversibleMetadata(__instance, binaryReader);
    }
}

[HarmonyPatch(typeof(SILCFile), nameof(SILCFile.Deserialize))]
internal static class SilcDeserializeMetadataPatch
{
    private static void Postfix(
        SILCFile __instance,
        BinaryReader binaryReader)
    {
        CustomContentDefinition? definition = Traverse.Create(__instance)
            .Field("definition")
            .GetValue<CustomContentDefinition>();
        if (definition is CustomContentDefinition_PlayerCharacter character)
            Plugin.ReadReversibleMetadata(character, binaryReader);
    }
}

[HarmonyPatch(typeof(CharacterAssetPack), nameof(CharacterAssetPack.Deserialize))]
internal static class LegacyAssetPackDeserializePatch
{
    private static void Postfix(
        CharacterAssetPack __instance,
        BinaryReader binaryReader)
    {
        Plugin.ReadLegacyLargeScale(__instance, binaryReader);
    }
}

[HarmonyPatch(
    typeof(CustomPlayerCharacterDefinitionEditorUI),
    nameof(CustomPlayerCharacterDefinitionEditorUI.Open))]
internal static class CharacterEditorOpenPatch
{
    private static void Postfix(
        CustomPlayerCharacterDefinitionEditorUI __instance)
    {
        Plugin.Instance?.OnEditorOpened(__instance);
    }
}

[HarmonyPatch(
    typeof(CustomPlayerCharacterDefinitionEditorUI),
    nameof(CustomPlayerCharacterDefinitionEditorUI.SetForEdit))]
internal static class CharacterEditorSetForEditPatch
{
    private static void Postfix(
        CustomPlayerCharacterDefinitionEditorUI __instance,
        CustomContentDefinition_PlayerCharacter __0)
    {
        Plugin.Instance?.OnEditorFieldsLoaded(__instance, __0);
    }
}

[HarmonyPatch(
    typeof(DialogSpriteOffsetUI),
    nameof(DialogSpriteOffsetUI.Open))]
internal static class DialogPositionerOpenPatch
{
    private static void Postfix(DialogSpriteOffsetUI __instance)
    {
        Plugin.Instance?.OnDialogPositionerOpened(__instance);
    }
}

[HarmonyPatch(typeof(DialogSpriteOffsetUI), "Update")]
internal static class DialogPositionerUpdatePatch
{
    private static void Prefix() =>
        Plugin.Instance?.BeforeDialogPositionerUpdate();

    private static void Postfix() =>
        Plugin.Instance?.AfterDialogPositionerUpdate();
}

[HarmonyPatch(
    typeof(DialogSpriteOffsetUI),
    nameof(DialogSpriteOffsetUI.Close))]
internal static class DialogPositionerClosePatch
{
    private static void Prefix() =>
        Plugin.Instance?.OnDialogPositionerClosing();
}

[HarmonyPatch(typeof(CustomPlayerCharacterDefinitionEditorUI), "Close")]
internal static class CharacterEditorClosePatch
{
    private static void Postfix() => Plugin.Instance?.OnEditorClosed();
}
