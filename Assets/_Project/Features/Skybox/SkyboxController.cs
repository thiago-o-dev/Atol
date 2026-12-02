using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Four skybox slots (Primary, Secondary, Tertiary, Quaternary). Each slot can hold a skybox Material
/// (cubemap material, or a Vefects Galaxy material) or a plain Cubemap.
/// ActivePrimary / ActiveSecondary choose which two slots are the ends of the fade:
/// fadeRatio 0 = slot ActivePrimary, fadeRatio 1 = slot ActiveSecondary.
/// </summary>
[ExecuteAlways]
public class SkyboxController : MonoBehaviour
{
    public const int SlotCount = 4;

    [Header("Skybox Slots (Material: cubemap skybox or Galaxy)")]
    public Material skybox1;
    public Material skybox2;
    public Material skybox3;
    public Material skybox4;

    [Header("Skybox Slots (Cubemap, used only if the slot's Material is empty)")]
    public Cubemap skybox1Cubemap;
    public Cubemap skybox2Cubemap;
    public Cubemap skybox3Cubemap;
    public Cubemap skybox4Cubemap;

    [Header("Which slots are blended (0 = Primary, 1 = Secondary, 2 = Tertiary, 3 = Quaternary)")]
    [Range(0, 3)] public int activePrimary = 0;
    [Range(0, 3)] public int activeSecondary = 1;

    [Tooltip("0 = ActivePrimary slot, 1 = ActiveSecondary slot.")]
    [Range(0f, 1f)]
    public float fadeRatio = 0f;

    [Tooltip("Re-copies the active slots every frame, so editing a Galaxy/skybox material live is reflected. Turn off to sync only when something is swapped.")]
    public bool liveSync = true;

    [Header("Realtime Reflection Cubemap (for Wave / water)")]
    [Tooltip("Renders the blended skybox into a cubemap and publishes it as the global _SkyBlendCube.")]
    public bool bakeReflectionCube = true;
    [Tooltip("Face size. 128 is plenty for blurred water reflections. Higher values use substantially more GPU memory.")]
    public int reflectionResolution = 128;
    [Tooltip("Re-bake every N frames (1 = every frame). The Galaxy stars animate, so lower values are smoother but more expensive.")]
    [Range(1, 8)] public int bakeEveryNFrames = 1;

    [Header("Low-Memory Reflection Settings")]
    [Tooltip("Automatically reduce reflection resolution and update frequency on devices with limited system or graphics memory. This only affects the water reflection cubemap, not the visible skybox.")]
    public bool adaptReflectionForLowMemoryDevices = true;
    [Tooltip("Maximum reflection face size used on low-memory devices.")]
    [Range(16, 256)] public int lowMemoryReflectionResolution = 64;
    [Tooltip("Minimum frame interval used on low-memory devices.")]
    [Range(1, 8)] public int lowMemoryBakeEveryNFrames = 4;
    [Tooltip("A device at or below this system-memory amount is treated as low-memory. Set to 0 to ignore system memory.")]
    [Min(0)] public int lowMemorySystemRamThresholdMB = 4096;
    [Tooltip("A device at or below this graphics-memory amount is treated as low-memory. Set to 0 to ignore graphics memory.")]
    [Min(0)] public int lowMemoryGraphicsMemoryThresholdMB = 2048;

    public RenderTexture ReflectionCube => reflectionRT;

    [Header("Internal Blend Material")]
    [SerializeField] private Material blendMaterial;

    // Change detection
    private readonly Material[] lastMats = new Material[SlotCount];
    private readonly Cubemap[] lastCubes = new Cubemap[SlotCount];
    private int lastActiveA = -1;
    private int lastActiveB = -1;
    private readonly Material[] lastAppliedMaterials = new Material[2];
    private readonly int[] lastAppliedSlots = { -1, -1 };
    private readonly bool[] hasAppliedSide = new bool[2];

    private RenderTexture reflectionRT;
    private RenderTextureFormat reflectionFormat;
    private int failedReflectionResolution = -1;
    private int lastReflectionBakeFrame = -1;
    private bool warnedAboutReflectionFailure;
    private CommandBuffer bakeCmd;

    // Fade requests are updated directly instead of spawning a coroutine. Cutscenes can
    // issue a new fade request before the previous one completes without accumulating
    // coroutine instances or allowing old requests to fight newer ones.
    private bool isFading;
    private float fadeStart;
    private float fadeTarget;
    private float fadeElapsed;
    private const float FadeDuration = 1f;
    private static readonly int SkyBlendCubeId = Shader.PropertyToID("_SkyBlendCube");
    private static readonly int SkyBlendEnabledId = Shader.PropertyToID("_SkyBlendEnabled");
    private static readonly int SkyBakeFaceId = Shader.PropertyToID("_SkyBakeFace");

    // ---- property ids -------------------------------------------------------
    private static readonly int FadeId = Shader.PropertyToID("_FadeRatio");
    private static readonly int Sky1ModeId = Shader.PropertyToID("_Sky1Mode");
    private static readonly int Sky2ModeId = Shader.PropertyToID("_Sky2Mode");
    private static readonly int Tex1Id = Shader.PropertyToID("_Tex1");
    private static readonly int Tex2Id = Shader.PropertyToID("_Tex2");
    private static readonly int Tint1Id = Shader.PropertyToID("_Tint1");
    private static readonly int Tint2Id = Shader.PropertyToID("_Tint2");
    private static readonly int Exposure1Id = Shader.PropertyToID("_Exposure1");
    private static readonly int Exposure2Id = Shader.PropertyToID("_Exposure2");
    private static readonly int SourceTexId = Shader.PropertyToID("_Tex");
    private static readonly int SourceTintId = Shader.PropertyToID("_Tint");
    private static readonly int SourceExposureId = Shader.PropertyToID("_Exposure");

    // Galaxy properties copied 1:1. Side 2 of the blend shader uses the same names as the
    // Galaxy material; side 1 uses the same names with the suffix "_S1".
    private static readonly string[] GalaxyFloats =
    {
        "_GalaxyEmissionIntensity", "_GalaxyBaseColorIntensity", "_GalaxyHueShift", "_GalaxySaturationShift",
        "_StarsTileOverall", "_StarsHueShift", "_StarsEmissionIntensity", "_StarsDistortion",
        "_StarsNoiseTileOverall",
        "_FresnelHueShift", "_FresnelEmissionIntensity", "_FresnelBias", "_FresnelScale",
        "_FresnelPower", "_FresnelInvert", "_FresnelHorizon", "_FresnelWidth",
        "_UseReflectionVector"
    };
    private static readonly string[] GalaxyColors = { "_GalaxyTint", "_StarsColor01", "_StarsColor02", "_FresnelColor" };
    private static readonly string[] GalaxyVectors = { "_StarsTile", "_StarsSpeed", "_StarsNoiseTile", "_StarsNoiseSpeed" };
    // Textures that also carry Tiling/Offset (used by the shader as _ST).
    private static readonly string[] GalaxyTexturesWithST = { "_StarsTexture", "_StarsNoiseTexture" };

    private class GalaxyIds
    {
        public int galaxyTex;
        public int[] floats, colors, vectors, stTextures;

        public GalaxyIds(string suffix)
        {
            galaxyTex = Shader.PropertyToID("_GalaxyTexture" + suffix);
            floats = Build(GalaxyFloats, suffix);
            colors = Build(GalaxyColors, suffix);
            vectors = Build(GalaxyVectors, suffix);
            stTextures = Build(GalaxyTexturesWithST, suffix);
        }

        private static int[] Build(string[] names, string suffix)
        {
            var ids = new int[names.Length];
            for (int i = 0; i < names.Length; i++) ids[i] = Shader.PropertyToID(names[i] + suffix);
            return ids;
        }
    }

    private static readonly GalaxyIds SourceIds = new GalaxyIds("");   // names in the Galaxy material
    private static readonly GalaxyIds Side1Ids = new GalaxyIds("_S1"); // names in the blend shader, side 1
    private static readonly GalaxyIds Side2Ids = SourceIds;            // names in the blend shader, side 2

    private void OnEnable()
    {
        failedReflectionResolution = -1;
        SyncMaterials(force: true);
    }

    private void OnDisable()
    {
        isFading = false;
        ReleaseReflection();
    }

    private void OnDestroy()
    {
        // OnDisable normally handles this, but OnDestroy also covers unusual editor and
        // domain-reload lifecycles.
        ReleaseReflection();
    }

    private void OnValidate()
    {
        reflectionResolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(reflectionResolution), 16, 1024);
        lowMemoryReflectionResolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(lowMemoryReflectionResolution), 16, 256);
        bakeEveryNFrames = Mathf.Clamp(bakeEveryNFrames, 1, 8);
        lowMemoryBakeEveryNFrames = Mathf.Clamp(lowMemoryBakeEveryNFrames, 1, 8);
        activePrimary = Mathf.Clamp(activePrimary, 0, SlotCount - 1);
        activeSecondary = Mathf.Clamp(activeSecondary, 0, SlotCount - 1);
    }

    private void Update()
    {
        UpdateFade();
        if (blendMaterial == null)
        {
            if (reflectionRT != null || bakeCmd != null)
                ReleaseReflection();
            return;
        }

        if (SlotsChanged())
            SyncMaterials(force: true);
        else if (liveSync)
            ApplySides();

        blendMaterial.SetFloat(FadeId, fadeRatio);

        if (RenderSettings.skybox != blendMaterial)
            RenderSettings.skybox = blendMaterial;

        if (bakeReflectionCube)
        {
            GetReflectionSettings(out int targetResolution, out int targetInterval);
            bool needsBake = reflectionRT == null || !reflectionRT.IsCreated() ||
                             reflectionRT.width != targetResolution ||
                             lastReflectionBakeFrame < 0 ||
                             Time.frameCount - lastReflectionBakeFrame >= targetInterval;
            if (needsBake && failedReflectionResolution != targetResolution)
                BakeReflection(targetResolution);
        }
        else if (reflectionRT != null || bakeCmd != null)
        {
            ReleaseReflection();
        }
        else
        {
            Shader.SetGlobalFloat(SkyBlendEnabledId, 0f);
        }
    }

    private void GetReflectionSettings(out int targetResolution, out int targetInterval)
    {
        targetResolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(reflectionResolution), 16, 1024);
        targetInterval = Mathf.Clamp(bakeEveryNFrames, 1, 8);

        if (!adaptReflectionForLowMemoryDevices || !IsLowMemoryDevice())
            return;

        targetResolution = Mathf.Min(targetResolution,
            Mathf.Clamp(Mathf.ClosestPowerOfTwo(lowMemoryReflectionResolution), 16, 256));
        targetInterval = Mathf.Max(targetInterval, Mathf.Clamp(lowMemoryBakeEveryNFrames, 1, 8));
    }

    private bool IsLowMemoryDevice()
    {
        int systemMemory = SystemInfo.systemMemorySize;
        int graphicsMemory = SystemInfo.graphicsMemorySize;

        bool lowSystemMemory = lowMemorySystemRamThresholdMB > 0 && systemMemory > 0 &&
                               systemMemory <= lowMemorySystemRamThresholdMB;
        bool lowGraphicsMemory = lowMemoryGraphicsMemoryThresholdMB > 0 && graphicsMemory > 0 &&
                                 graphicsMemory <= lowMemoryGraphicsMemoryThresholdMB;
        return lowSystemMemory || lowGraphicsMemory;
    }

    private bool TryCreateReflection(int resolution)
    {
        // Keep HDR whenever the device supports it. ARGBHalf is the existing format and
        // preserves bright Galaxy emission; DefaultHDR is a compact HDR fallback on some
        // platforms. ARGB32 is the last-resort fallback for devices without HDR RT support.
        RenderTextureFormat format = RenderTextureFormat.ARGBHalf;
        if (!SystemInfo.SupportsRenderTextureFormat(format))
        {
            format = RenderTextureFormat.DefaultHDR;
            if (!SystemInfo.SupportsRenderTextureFormat(format))
                format = RenderTextureFormat.ARGB32;
        }

        if (reflectionRT != null && reflectionRT.width == resolution &&
            reflectionFormat == format && reflectionRT.IsCreated())
            return true;

        // Do not retry a known failed allocation every frame. A changed resolution is a
        // meaningful new attempt (for example, after switching to low-memory settings).
        if (failedReflectionResolution == resolution)
            return false;

        ReleaseReflection();

        reflectionRT = new RenderTexture(resolution, resolution, 0, format, RenderTextureReadWrite.Linear)
        {
            name = "SkyBlendCube",
            dimension = TextureDimension.Cube,
            useMipMap = true,
            autoGenerateMips = false,
            filterMode = FilterMode.Trilinear,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave,
            antiAliasing = 1
        };

        if (!reflectionRT.Create() || !reflectionRT.IsCreated())
        {
            ReleaseReflection();
            failedReflectionResolution = resolution;
            if (!warnedAboutReflectionFailure)
            {
                Debug.LogWarning("SkyboxController: Could not create the reflection cubemap. Water will use its fallback reflection instead.", this);
                warnedAboutReflectionFailure = true;
            }
            return false;
        }

        reflectionFormat = format;
        failedReflectionResolution = -1;
        lastReflectionBakeFrame = -1;
        return true;
    }

    private void BakeReflection(int targetResolution)
    {
        int pass = blendMaterial.FindPass("CubeBake");
        if (pass < 0) return; // old shader without the bake pass
        if (!TryCreateReflection(targetResolution))
            return;

        if (bakeCmd == null) bakeCmd = new CommandBuffer { name = "Bake Skybox Cubemap" };
        bakeCmd.Clear();
        for (int face = 0; face < 6; face++)
        {
            bakeCmd.SetRenderTarget(reflectionRT, 0, (CubemapFace)face);
            bakeCmd.SetGlobalFloat(SkyBakeFaceId, face);
            bakeCmd.DrawProcedural(Matrix4x4.identity, blendMaterial, pass, MeshTopology.Triangles, 3);
        }

        Graphics.ExecuteCommandBuffer(bakeCmd);
        reflectionRT.GenerateMips();

        Shader.SetGlobalTexture(SkyBlendCubeId, reflectionRT);
        Shader.SetGlobalFloat(SkyBlendEnabledId, 1f);
        lastReflectionBakeFrame = Time.frameCount;
    }

    private void ReleaseReflection()
    {
        // Clear the global reference before destroying the native GPU resource. Otherwise
        // other shaders can briefly retain a reference to a released RenderTexture.
        Shader.SetGlobalFloat(SkyBlendEnabledId, 0f);
        Shader.SetGlobalTexture(SkyBlendCubeId, null);

        if (reflectionRT != null)
        {
            reflectionRT.Release();
            if (Application.isPlaying) Destroy(reflectionRT); else DestroyImmediate(reflectionRT);
            reflectionRT = null;
        }

        if (bakeCmd != null)
        {
            bakeCmd.Release();
            bakeCmd = null;
        }

        lastReflectionBakeFrame = -1;
    }

    // ---- slot helpers ----------------------------------------------------------

    private Material GetMat(int i)
    {
        switch (i) { case 0: return skybox1; case 1: return skybox2; case 2: return skybox3; default: return skybox4; }
    }

    private Cubemap GetCube(int i)
    {
        switch (i) { case 0: return skybox1Cubemap; case 1: return skybox2Cubemap; case 2: return skybox3Cubemap; default: return skybox4Cubemap; }
    }

    private bool SlotsChanged()
    {
        if (activePrimary != lastActiveA || activeSecondary != lastActiveB) return true;
        for (int i = 0; i < SlotCount; i++)
            if (GetMat(i) != lastMats[i] || GetCube(i) != lastCubes[i]) return true;
        return false;
    }

    public void SyncMaterials(bool force = false)
    {
        if (blendMaterial == null) return;

        ApplySides();

        for (int i = 0; i < SlotCount; i++) { lastMats[i] = GetMat(i); lastCubes[i] = GetCube(i); }
        lastActiveA = activePrimary;
        lastActiveB = activeSecondary;
    }

    // Both sides of the shader accept a cubemap or a Galaxy, so any two slots can be blended
    // (including two different Galaxies at once).
    private void ApplySides()
    {
        ApplySide(Mathf.Clamp(activePrimary, 0, SlotCount - 1), 1);
        ApplySide(Mathf.Clamp(activeSecondary, 0, SlotCount - 1), 2);
    }

    private static readonly Color NeutralTint = new Color(0.5f, 0.5f, 0.5f, 0.5f);

    private void ApplySide(int slot, int side)
    {
        int sideIndex = side - 1;
        int modeId = side == 1 ? Sky1ModeId : Sky2ModeId;
        int cubeTextureId = side == 1 ? Tex1Id : Tex2Id;
        int tintId = side == 1 ? Tint1Id : Tint2Id;
        int exposureId = side == 1 ? Exposure1Id : Exposure2Id;
        var galaxyIds = side == 1 ? Side1Ids : Side2Ids;
        var m = GetMat(slot);
        bool isGalaxy = m != null && m.HasProperty(SourceIds.galaxyTex);
        bool wasGalaxy = blendMaterial.GetFloat(modeId) > 0.5f;
        bool sourceChanged = !hasAppliedSide[sideIndex] ||
                             lastAppliedSlots[sideIndex] != slot ||
                             lastAppliedMaterials[sideIndex] != m;

        // Only clear on a mode/source transition. Clearing and reassigning every frame
        // would itself create needless texture-binding churn while liveSync is enabled.
        if (sourceChanged || wasGalaxy != isGalaxy)
        {
            if (isGalaxy)
                blendMaterial.SetTexture(cubeTextureId, null);
            ClearGalaxyTextures(galaxyIds);
        }

        if (isGalaxy)
        {
            CopyGalaxy(m, galaxyIds);
            blendMaterial.SetFloat(modeId, 1f);
        }
        else
        {
            blendMaterial.SetFloat(modeId, 0f);

            if (m != null)
            {
                if (m.HasProperty(SourceTexId))
                    blendMaterial.SetTexture(cubeTextureId, m.GetTexture(SourceTexId));
                else
                    blendMaterial.SetTexture(cubeTextureId, null);

                if (m.HasProperty(SourceTintId)) blendMaterial.SetColor(tintId, m.GetColor(SourceTintId));
                if (m.HasProperty(SourceExposureId)) blendMaterial.SetFloat(exposureId, m.GetFloat(SourceExposureId));
            }
            else
            {
                var c = GetCube(slot);
                if (c != null)
                {
                    // Plain cubemap: neutral tint (0.5 becomes 1.0 after the shader's color-space double), exposure 1.
                    blendMaterial.SetTexture(cubeTextureId, c);
                }
                else
                {
                    // An empty slot must not continue displaying or retaining the previous slot's texture.
                    blendMaterial.SetTexture(cubeTextureId, null);
                }

                blendMaterial.SetColor(tintId, NeutralTint);
                blendMaterial.SetFloat(exposureId, 1f);
            }
        }

        lastAppliedMaterials[sideIndex] = m;
        lastAppliedSlots[sideIndex] = slot;
        hasAppliedSide[sideIndex] = true;
    }

    private void ClearGalaxyTextures(GalaxyIds ids)
    {
        blendMaterial.SetTexture(ids.galaxyTex, null);
        for (int i = 0; i < ids.stTextures.Length; i++)
            blendMaterial.SetTexture(ids.stTextures[i], null);
    }

    // ---- UnityEvent API ------------------------------------------------------
    // Each slot has a (Material) and a (Cubemap) overload; setting one clears the other,
    // so the last call wins. Slots can be filled while inactive and selected later with SetActive*.

    private void SetSlot(int slot, Material m, Cubemap c)
    {
        switch (slot)
        {
            case 0: skybox1 = m; skybox1Cubemap = c; break;
            case 1: skybox2 = m; skybox2Cubemap = c; break;
            case 2: skybox3 = m; skybox3Cubemap = c; break;
            default: skybox4 = m; skybox4Cubemap = c; break;
        }
        SyncMaterials(force: true);
    }

    public void SetSkyboxPrimary(Material material)      => SetSlot(0, material, null);
    public void SetSkyboxPrimary(Cubemap cubemap)        => SetSlot(0, null, cubemap);
    public void SetSkyboxSecondary(Material material)    => SetSlot(1, material, null);
    public void SetSkyboxSecondary(Cubemap cubemap)      => SetSlot(1, null, cubemap);
    public void SetSkyboxTertiary(Material material)     => SetSlot(2, material, null);
    public void SetSkyboxTertiary(Cubemap cubemap)       => SetSlot(2, null, cubemap);
    public void SetSkyboxQuaternary(Material material)   => SetSlot(3, material, null);
    public void SetSkyboxQuaternary(Cubemap cubemap)     => SetSlot(3, null, cubemap);

    /// <summary>Slot (0-3) used at fadeRatio 0.</summary>
    public void SetActivePrimary(int slot)
    {
        activePrimary = Mathf.Clamp(slot, 0, SlotCount - 1);
        SyncMaterials(force: true);
    }

    /// <summary>Slot (0-3) used at fadeRatio 1.</summary>
    public void SetActiveSecondary(int slot)
    {
        activeSecondary = Mathf.Clamp(slot, 0, SlotCount - 1);
        SyncMaterials(force: true);
    }

    /// <summary>Changes both ends of the blend in one sync operation.</summary>
    public void SetActiveSlots(int primary, int secondary)
    {
        activePrimary = Mathf.Clamp(primary, 0, SlotCount - 1);
        activeSecondary = Mathf.Clamp(secondary, 0, SlotCount - 1);
        SyncMaterials(force: true);
    }

    public void SetFadeRatio(float value)
    {
        isFading = false;
        fadeRatio = Mathf.Clamp01(value);
    }

    /// <summary>
    /// Smoothly moves the current fade ratio to the requested value over one second.
    /// Calling this again replaces the in-progress fade instead of starting another coroutine.
    /// </summary>
    public void Fade1SecondRatio(float targetRatio)
    {
        fadeStart = Mathf.Clamp01(fadeRatio);
        fadeTarget = Mathf.Clamp01(targetRatio);
        fadeElapsed = 0f;
        isFading = !Mathf.Approximately(fadeStart, fadeTarget);
        if (!isFading)
            fadeRatio = fadeTarget;
    }

    private void UpdateFade()
    {
        if (!isFading) return;

        fadeElapsed += Application.isPlaying ? Time.deltaTime : Time.unscaledDeltaTime;
        float t = Mathf.Clamp01(fadeElapsed / FadeDuration);
        float easedT = t * t * (3f - 2f * t);
        fadeRatio = Mathf.Lerp(fadeStart, fadeTarget, easedT);

        if (t >= 1f)
        {
            fadeRatio = fadeTarget;
            isFading = false;
        }
    }
    private void CopyGalaxy(Material src, GalaxyIds dst)
    {
        blendMaterial.SetTexture(dst.galaxyTex, src.GetTexture(SourceIds.galaxyTex));

        for (int i = 0; i < SourceIds.stTextures.Length; i++)
        {
            int sid = SourceIds.stTextures[i], did = dst.stTextures[i];
            if (!src.HasProperty(sid)) continue;
            blendMaterial.SetTexture(did, src.GetTexture(sid));
            blendMaterial.SetTextureScale(did, src.GetTextureScale(sid));
            blendMaterial.SetTextureOffset(did, src.GetTextureOffset(sid));
        }

        for (int i = 0; i < SourceIds.floats.Length; i++)
            if (src.HasProperty(SourceIds.floats[i])) blendMaterial.SetFloat(dst.floats[i], src.GetFloat(SourceIds.floats[i]));

        for (int i = 0; i < SourceIds.colors.Length; i++)
            if (src.HasProperty(SourceIds.colors[i])) blendMaterial.SetColor(dst.colors[i], src.GetColor(SourceIds.colors[i]));

        for (int i = 0; i < SourceIds.vectors.Length; i++)
            if (src.HasProperty(SourceIds.vectors[i])) blendMaterial.SetVector(dst.vectors[i], src.GetVector(SourceIds.vectors[i]));
    }
}
