using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Splits a regular water surface mesh into smaller renderer bounds at runtime.
/// Unity then performs native per-camera frustum culling for each chunk. This uses
/// each camera's actual view/projection matrices (rotation, FOV, aspect and clip
/// planes), so the vertex shader is only submitted for chunks intersecting a view.
///
/// The original MeshRenderer is retained as the simulation/bounds owner, but its
/// draw is suppressed while the generated child renderers are active.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
[DefaultExecutionOrder(32000)]
public sealed class WaterMeshFrustumChunks : MonoBehaviour
{
    [Header("Camera Frustum Chunking")]
    [Tooltip("Number of chunks along each local X/Z axis. 6 creates 36 renderers; higher values improve culling granularity but add draw calls.")]
    [SerializeField, Range(1, 8)] private int chunksPerAxis = 6;
    [Tooltip("Extra local-space X/Z bounds padding for horizontal GPU wave displacement, in world metres before object scale.")]
    [SerializeField, Min(0f)] private float horizontalBoundsPaddingMeters = 8f;
    [Tooltip("Extra local-space Y bounds padding for vertical GPU wave displacement, in world metres before object scale.")]
    [SerializeField, Min(0f)] private float verticalBoundsPaddingMeters = 10f;
    [Tooltip("Disable to keep the source water mesh as one renderer.")]
    [SerializeField] private bool enableChunking = true;

    [Header("Explicit Main Camera Culling")]
    [Tooltip("Explicitly test each chunk against the selected camera before rendering. Empty uses Camera.main. Other cameras are allowed to render the complete water surface.")]
    [SerializeField] private Camera cullingCamera;
    [Tooltip("Use camera frustum tests to force-render only chunks inside the main camera view.")]
    [SerializeField] private bool cullAgainstMainCamera = true;

    private readonly List<MeshRenderer> chunkRenderers = new List<MeshRenderer>(64);
    private readonly List<Mesh> chunkMeshes = new List<Mesh>(64);
    private readonly List<bool> originalChunkForceRenderingOff = new List<bool>(64);
    private readonly Plane[] cameraFrustumPlanes = new Plane[6];
    private MeshFilter sourceFilter;
    private MeshRenderer sourceRenderer;
    private Mesh sourceMesh;
    private bool originalForceRenderingOff;
    private bool hasCapturedRendererState;
    private bool chunksBuilt;
    private Vector3 lastBoundsScale;
    private bool hasLastBoundsScale;
    private bool cameraCallbacksSubscribed;

    public bool HasChunks => chunksBuilt && chunkRenderers.Count > 0;
    public int ChunkCount => chunkRenderers.Count;

    private sealed class ChunkData
    {
        public readonly Dictionary<int, int> vertexLookup = new Dictionary<int, int>(256);
        public readonly List<Vector3> vertices = new List<Vector3>(256);
        public readonly List<Vector3> normals = new List<Vector3>(256);
        public readonly List<Vector4> tangents = new List<Vector4>(256);
        public readonly List<Color32> colors = new List<Color32>(256);
        public readonly List<Vector4>[] uvs;
        public readonly List<int>[] submeshIndices;

        public ChunkData(int submeshCount, int uvChannelCount)
        {
            submeshIndices = new List<int>[submeshCount];
            for (int i = 0; i < submeshCount; i++)
                submeshIndices[i] = new List<int>(384);

            uvs = new List<Vector4>[uvChannelCount];
            for (int i = 0; i < uvChannelCount; i++)
                uvs[i] = new List<Vector4>(256);
        }
    }

    private void Awake()
    {
        sourceFilter = GetComponent<MeshFilter>();
        sourceRenderer = GetComponent<MeshRenderer>();
    }

    private void OnEnable()
    {
        if (!Application.isPlaying || !enableChunking)
            return;

        BuildChunksIfNeeded();
        if (enableChunking && !HasChunks)
            Debug.LogWarning("WaterMeshFrustumChunks: No water chunks were built; the original full-surface renderer will remain active, so per-chunk culling is unavailable. Check that the source mesh contains triangle submeshes spanning local X/Z.", this);
        SubscribeToCameraCallbacks();
    }

    private void OnDisable()
    {
        UnsubscribeFromCameraCallbacks();
        RestoreSourceRenderer();
        DestroyChunks();
    }

    private void OnDestroy()
    {
        RestoreSourceRenderer();
        DestroyChunks();
    }

    private void OnValidate()
    {
        chunksPerAxis = Mathf.Clamp(chunksPerAxis, 1, 8);
        horizontalBoundsPaddingMeters = Mathf.Max(0f, horizontalBoundsPaddingMeters);
        verticalBoundsPaddingMeters = Mathf.Max(0f, verticalBoundsPaddingMeters);
    }

    private void LateUpdate()
    {
        // Preserve the existing water renderer's public enabled/disabled control.
        // The root renderer no longer draws, so mirror that state to the chunks.
        if (!HasChunks || sourceRenderer == null)
            return;

        bool shouldBeEnabled = sourceRenderer.enabled;
        for (int i = 0; i < chunkRenderers.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            if (renderer != null && renderer.enabled != shouldBeEnabled)
                renderer.enabled = shouldBeEnabled;
        }

        Vector3 currentScale = transform.lossyScale;
        if (!hasLastBoundsScale || (currentScale - lastBoundsScale).sqrMagnitude > 0.000001f)
            UpdateChunkBounds(currentScale);

        // Also evaluate once late in the frame. The camera callbacks below repeat
        // this immediately before rendering, after camera rigs have applied their pose.
        if (cullAgainstMainCamera)
            ApplyCullingForCamera(ResolveCullingCamera());
        else
            RestoreChunkForceRenderingOff();
    }

    private void OnCameraPreCull(Camera camera)
    {
        ApplyCullingForRenderingCamera(camera);
    }

    private void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
    {
        ApplyCullingForRenderingCamera(camera);
    }

    private void SubscribeToCameraCallbacks()
    {
        if (cameraCallbacksSubscribed)
            return;

        Camera.onPreCull += OnCameraPreCull;
        RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        cameraCallbacksSubscribed = true;
    }

    private void UnsubscribeFromCameraCallbacks()
    {
        if (!cameraCallbacksSubscribed)
            return;

        Camera.onPreCull -= OnCameraPreCull;
        RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
        cameraCallbacksSubscribed = false;
    }

    private Camera ResolveCullingCamera()
    {
        if (cullingCamera != null && cullingCamera.isActiveAndEnabled)
            return cullingCamera;

        Camera main = Camera.main;
        if (main != null)
            return main;

        // Do not silently disable culling when a project uses a custom camera tag.
        // Fall back to the first-rendered active game camera (lowest depth;
        // SceneView/reflection cameras are excluded by CameraType.Game).
        Camera best = null;
        Camera[] cameras = Camera.allCameras;
        for (int i = 0; i < cameras.Length; i++)
        {
            Camera candidate = cameras[i];
            if (candidate == null || !candidate.isActiveAndEnabled ||
                candidate.cameraType != CameraType.Game)
                continue;

            if (best == null || candidate.depth < best.depth)
                best = candidate;
        }

        return best;
    }

    private void ApplyCullingForRenderingCamera(Camera renderingCamera)
    {
        if (!HasChunks)
            return;

        if (!cullAgainstMainCamera)
        {
            RestoreChunkForceRenderingOff();
            return;
        }

        if (renderingCamera == null || renderingCamera.cameraType != CameraType.Game)
        {
            // Do not carry a game-camera decision into SceneView/reflection renders.
            // Unity still performs its native renderer-bounds culling for those views.
            RestoreChunkForceRenderingOff();
            return;
        }

        // Cull against the camera that is actually about to render. This includes
        // the main camera and any game-camera overlays/secondary views, and avoids
        // relying on the MainCamera tag during the render callback.
        ApplyCullingForCamera(renderingCamera);
    }

    private void ApplyCullingForCamera(Camera camera)
    {
        if (!HasChunks)
            return;

        if (!cullAgainstMainCamera || camera == null)
        {
            RestoreChunkForceRenderingOff();
            return;
        }

        // This API derives planes from the camera's current view/projection matrices,
        // including transform rotation, FOV/orthographic size, aspect and clip planes.
        GeometryUtility.CalculateFrustumPlanes(camera, cameraFrustumPlanes);

        for (int i = 0; i < chunkRenderers.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            if (renderer == null)
                continue;

            bool originalForceOff = i < originalChunkForceRenderingOff.Count &&
                originalChunkForceRenderingOff[i];
            bool insideView = renderer.enabled &&
                GeometryUtility.TestPlanesAABB(cameraFrustumPlanes, renderer.bounds);
            renderer.forceRenderingOff = originalForceOff || !insideView;
        }
    }

    private void RestoreChunkForceRenderingOff()
    {
        for (int i = 0; i < chunkRenderers.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            if (renderer == null)
                continue;

            renderer.forceRenderingOff = i < originalChunkForceRenderingOff.Count &&
                originalChunkForceRenderingOff[i];
        }
    }

    private void BuildChunksIfNeeded()
    {
        if (sourceFilter == null)
            sourceFilter = GetComponent<MeshFilter>();
        if (sourceRenderer == null)
            sourceRenderer = GetComponent<MeshRenderer>();
        if (sourceFilter == null || sourceRenderer == null)
            return;

        Mesh currentMesh = sourceFilter.sharedMesh;
        if (chunksBuilt && currentMesh == sourceMesh)
            return;

        RestoreSourceRenderer();
        DestroyChunks();
        sourceMesh = currentMesh;

        if (sourceMesh == null || sourceMesh.vertexCount < 3 || sourceMesh.subMeshCount == 0)
            return;

        Vector3[] sourceVertices = sourceMesh.vertices;
        if (sourceVertices == null || sourceVertices.Length != sourceMesh.vertexCount)
            return;

        int submeshCount = sourceMesh.subMeshCount;
        for (int submesh = 0; submesh < submeshCount; submesh++)
        {
            if (sourceMesh.GetTopology(submesh) != MeshTopology.Triangles)
            {
                Debug.LogWarning("WaterMeshFrustumChunks: The source water mesh must use triangle submeshes. Keeping the original renderer.", this);
                return;
            }
        }

        Bounds sourceBounds = sourceMesh.bounds;
        if (sourceBounds.size.x <= 0.001f || sourceBounds.size.z <= 0.001f)
        {
            Debug.LogWarning("WaterMeshFrustumChunks: The source mesh must span local X and Z. Keeping the original renderer.", this);
            return;
        }

        int gridCount = chunksPerAxis;
        const int uvChannelCount = 8;
        ChunkData[] data = new ChunkData[gridCount * gridCount];
        for (int i = 0; i < data.Length; i++)
            data[i] = new ChunkData(submeshCount, uvChannelCount);

        Vector3[] sourceNormals = sourceMesh.normals;
        Vector4[] sourceTangents = sourceMesh.tangents;
        Color32[] sourceColors = sourceMesh.colors32;
        List<Vector4>[] sourceUvs = new List<Vector4>[uvChannelCount];
        for (int channel = 0; channel < uvChannelCount; channel++)
        {
            List<Vector4> values = new List<Vector4>();
            sourceMesh.GetUVs(channel, values);
            sourceUvs[channel] = values.Count == sourceMesh.vertexCount ? values : null;
        }

        bool copyNormals = sourceNormals != null && sourceNormals.Length == sourceVertices.Length;
        bool copyTangents = sourceTangents != null && sourceTangents.Length == sourceVertices.Length;
        bool copyColors = sourceColors != null && sourceColors.Length == sourceVertices.Length;

        for (int submesh = 0; submesh < submeshCount; submesh++)
        {
            int[] indices = sourceMesh.GetIndices(submesh, true);
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int i0 = indices[i];
                int i1 = indices[i + 1];
                int i2 = indices[i + 2];
                if ((uint)i0 >= (uint)sourceVertices.Length ||
                    (uint)i1 >= (uint)sourceVertices.Length ||
                    (uint)i2 >= (uint)sourceVertices.Length)
                    continue;

                Vector3 centroid = (sourceVertices[i0] + sourceVertices[i1] + sourceVertices[i2]) * (1f / 3f);
                int chunkX = GetChunkCoordinate(centroid.x, sourceBounds.min.x, sourceBounds.max.x, gridCount);
                int chunkZ = GetChunkCoordinate(centroid.z, sourceBounds.min.z, sourceBounds.max.z, gridCount);
                ChunkData chunk = data[chunkZ * gridCount + chunkX];

                chunk.submeshIndices[submesh].Add(GetOrAddVertex(chunk, i0, sourceVertices,
                    sourceNormals, sourceTangents, sourceColors, sourceUvs,
                    copyNormals, copyTangents, copyColors));
                chunk.submeshIndices[submesh].Add(GetOrAddVertex(chunk, i1, sourceVertices,
                    sourceNormals, sourceTangents, sourceColors, sourceUvs,
                    copyNormals, copyTangents, copyColors));
                chunk.submeshIndices[submesh].Add(GetOrAddVertex(chunk, i2, sourceVertices,
                    sourceNormals, sourceTangents, sourceColors, sourceUvs,
                    copyNormals, copyTangents, copyColors));
            }
        }

        for (int i = 0; i < data.Length; i++)
        {
            ChunkData chunk = data[i];
            if (chunk.vertices.Count == 0)
                continue;

            Mesh chunkMesh = CreateChunkMesh(chunk, submeshCount, copyNormals, copyTangents,
                copyColors, sourceUvs);
            if (chunkMesh == null)
                continue;

            GameObject chunkObject = new GameObject("Water Chunk " + i.ToString("00"));
            chunkObject.layer = gameObject.layer;
            chunkObject.transform.SetParent(transform, false);
            chunkObject.transform.localPosition = Vector3.zero;
            chunkObject.transform.localRotation = Quaternion.identity;
            chunkObject.transform.localScale = Vector3.one;

            MeshFilter filter = chunkObject.AddComponent<MeshFilter>();
            filter.sharedMesh = chunkMesh;
            MeshRenderer renderer = chunkObject.AddComponent<MeshRenderer>();
            CopyRendererSettings(sourceRenderer, renderer);

            chunkMeshes.Add(chunkMesh);
            chunkRenderers.Add(renderer);
            originalChunkForceRenderingOff.Add(renderer.forceRenderingOff);
        }

        if (chunkRenderers.Count == 0)
            return;

        if (!hasCapturedRendererState)
        {
            originalForceRenderingOff = sourceRenderer.forceRenderingOff;
            hasCapturedRendererState = true;
        }

        // Keep the root renderer enabled so SpectralOceanFFT can use its bounds for
        // visibility decisions and keep its property block. Only its draw is disabled.
        sourceRenderer.forceRenderingOff = true;
        chunksBuilt = true;
        UpdateChunkBounds(transform.lossyScale);

        MaterialPropertyBlock propertyBlock = new MaterialPropertyBlock();
        sourceRenderer.GetPropertyBlock(propertyBlock);
        SetPropertyBlock(propertyBlock);
    }

    private void UpdateChunkBounds(Vector3 scale)
    {
        for (int i = 0; i < chunkRenderers.Count && i < chunkMeshes.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            Mesh mesh = chunkMeshes[i];
            if (renderer == null || mesh == null)
                continue;

            Bounds localBounds = mesh.bounds;
            float localXPad = horizontalBoundsPaddingMeters /
                Mathf.Max(Mathf.Abs(scale.x), 0.0001f);
            float localYPad = verticalBoundsPaddingMeters /
                Mathf.Max(Mathf.Abs(scale.y), 0.0001f);
            float localZPad = horizontalBoundsPaddingMeters /
                Mathf.Max(Mathf.Abs(scale.z), 0.0001f);
            localBounds.Expand(new Vector3(localXPad * 2f, localYPad * 2f, localZPad * 2f));
            renderer.localBounds = localBounds;
        }

        lastBoundsScale = scale;
        hasLastBoundsScale = true;
    }

    private static int GetChunkCoordinate(float value, float min, float max, int count)
    {
        float normalized = Mathf.Clamp01((value - min) / Mathf.Max(max - min, 0.0001f));
        return Mathf.Min(count - 1, Mathf.FloorToInt(normalized * count));
    }

    private static int GetOrAddVertex(ChunkData chunk, int sourceIndex,
        Vector3[] vertices, Vector3[] normals, Vector4[] tangents, Color32[] colors,
        List<Vector4>[] uvs, bool copyNormals, bool copyTangents, bool copyColors)
    {
        if (chunk.vertexLookup.TryGetValue(sourceIndex, out int localIndex))
            return localIndex;

        localIndex = chunk.vertices.Count;
        chunk.vertexLookup.Add(sourceIndex, localIndex);
        chunk.vertices.Add(vertices[sourceIndex]);

        if (copyNormals)
            chunk.normals.Add(normals[sourceIndex]);
        if (copyTangents)
            chunk.tangents.Add(tangents[sourceIndex]);
        if (copyColors)
            chunk.colors.Add(colors[sourceIndex]);

        for (int channel = 0; channel < uvs.Length; channel++)
        {
            if (uvs[channel] != null)
                chunk.uvs[channel].Add(uvs[channel][sourceIndex]);
        }

        return localIndex;
    }

    private static Mesh CreateChunkMesh(ChunkData chunk, int submeshCount,
        bool copyNormals, bool copyTangents, bool copyColors, List<Vector4>[] sourceUvs)
    {
        Mesh mesh = new Mesh
        {
            name = "Water Frustum Chunk",
            indexFormat = IndexFormat.UInt16
        };
        mesh.SetVertices(chunk.vertices);
        if (copyNormals)
            mesh.SetNormals(chunk.normals);
        if (copyTangents)
            mesh.SetTangents(chunk.tangents);
        if (copyColors)
            mesh.SetColors(chunk.colors);

        for (int channel = 0; channel < sourceUvs.Length; channel++)
        {
            if (sourceUvs[channel] != null)
                mesh.SetUVs(channel, chunk.uvs[channel]);
        }

        mesh.subMeshCount = submeshCount;
        for (int submesh = 0; submesh < submeshCount; submesh++)
            mesh.SetTriangles(chunk.submeshIndices[submesh], submesh, false);
        mesh.RecalculateBounds();
        mesh.UploadMeshData(true);
        return mesh;
    }

    private static void CopyRendererSettings(MeshRenderer source, MeshRenderer destination)
    {
        destination.sharedMaterials = source.sharedMaterials;
        destination.shadowCastingMode = source.shadowCastingMode;
        destination.receiveShadows = source.receiveShadows;
        destination.lightProbeUsage = source.lightProbeUsage;
        destination.reflectionProbeUsage = source.reflectionProbeUsage;
        destination.probeAnchor = source.probeAnchor;
        destination.motionVectorGenerationMode = source.motionVectorGenerationMode;
        destination.renderingLayerMask = source.renderingLayerMask;
        destination.rendererPriority = source.rendererPriority;
        destination.allowOcclusionWhenDynamic = source.allowOcclusionWhenDynamic;
        destination.sortingLayerID = source.sortingLayerID;
        destination.sortingOrder = source.sortingOrder;
        destination.forceRenderingOff = source.forceRenderingOff;
        destination.enabled = source.enabled;
    }

    public void SetPropertyBlock(MaterialPropertyBlock propertyBlock)
    {
        if (!HasChunks || propertyBlock == null)
            return;

        for (int i = 0; i < chunkRenderers.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            if (renderer != null)
                renderer.SetPropertyBlock(propertyBlock);
        }
    }

    public bool IsVisibleFrom(Plane[] frustumPlanes)
    {
        if (!HasChunks || frustumPlanes == null)
            return false;

        for (int i = 0; i < chunkRenderers.Count; i++)
        {
            MeshRenderer renderer = chunkRenderers[i];
            if (renderer != null && renderer.enabled &&
                GeometryUtility.TestPlanesAABB(frustumPlanes, renderer.bounds))
                return true;
        }

        return false;
    }

    private void RestoreSourceRenderer()
    {
        if (sourceRenderer != null && hasCapturedRendererState)
            sourceRenderer.forceRenderingOff = originalForceRenderingOff;
        hasCapturedRendererState = false;
    }

    private void DestroyChunks()
    {
        for (int i = chunkRenderers.Count - 1; i >= 0; i--)
        {
            if (chunkRenderers[i] != null)
                DestroyGeneratedObject(chunkRenderers[i].gameObject);
        }
        chunkRenderers.Clear();
        originalChunkForceRenderingOff.Clear();

        for (int i = chunkMeshes.Count - 1; i >= 0; i--)
        {
            if (chunkMeshes[i] != null)
                DestroyGeneratedObject(chunkMeshes[i]);
        }
        chunkMeshes.Clear();
        chunksBuilt = false;
        sourceMesh = null;
        hasLastBoundsScale = false;
    }

    private static void DestroyGeneratedObject(Object target)
    {
        if (target == null)
            return;
        if (Application.isPlaying)
            Object.Destroy(target);
        else
            Object.DestroyImmediate(target);
    }
}
