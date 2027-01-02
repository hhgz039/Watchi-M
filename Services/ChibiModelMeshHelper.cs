using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using WatchiM.Models;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace WatchiM.Services;

/// <summary>
/// Runtime container for a loaded 3D character model and optional morph-target animation.
/// </summary>
public sealed class LoadedPlayerModel
{
    public required Model3DGroup ModelGroup { get; init; }
    public IReadOnlyList<MorphAnimationPlayer> MorphAnimations { get; init; } = Array.Empty<MorphAnimationPlayer>();
    public MorphAnimationPlayer? MorphAnimation => MorphAnimations.Count > 0 ? MorphAnimations[0] : null;
}

/// <summary>
/// Zero-allocation double-buffered Point3DCollection ping-pong evaluator for glTF morph-target animations.
/// Must be mutated on the WPF UI thread that created TargetMesh.
/// </summary>
public sealed class MorphAnimationPlayer
{
    private readonly MeshGeometry3D _targetMesh;
    private readonly Point3D[] _basePositions;
    private readonly Point3DCollection _poolA;
    private readonly Point3DCollection _poolB;
    private readonly int[] _activeVertexIndices;
    private readonly float[] _packedDeltas; // [k * TargetCount * 3 + t * 3 + axis]
    private readonly float[] _times;
    private readonly float[] _keyframeWeights; // [frame * TargetCount + t]
    private readonly int _targetCount;
    private readonly bool _isStep;
    private readonly float[] _scratchWeights;

    public double DurationSeconds { get; }

    public MorphAnimationPlayer(
        MeshGeometry3D targetMesh,
        Point3D[] basePositions,
        Point3DCollection poolA,
        Point3DCollection poolB,
        int[] activeVertexIndices,
        float[] packedDeltas,
        float[] times,
        float[] keyframeWeights,
        int targetCount,
        bool isStep)
    {
        _targetMesh = targetMesh;
        _basePositions = basePositions;
        _poolA = poolA;
        _poolB = poolB;
        _activeVertexIndices = activeVertexIndices;
        _packedDeltas = packedDeltas;
        _times = times;
        _keyframeWeights = keyframeWeights;
        _targetCount = targetCount;
        _isStep = isStep;
        _scratchWeights = new float[targetCount];
        DurationSeconds = times.Length > 0 ? Math.Max(0.1, times[^1]) : 1.0;
    }

    public void ApplyTime(double timeSeconds)
    {
        if (_times.Length == 0 || _targetCount == 0 || _activeVertexIndices.Length == 0)
            return;

        double wrapped = timeSeconds % DurationSeconds;
        if (wrapped < 0)
            wrapped += DurationSeconds;

        SampleWeights((float)wrapped);

        Point3DCollection targetPool = ReferenceEquals(_targetMesh.Positions, _poolA) ? _poolB : _poolA;
        int stride = _targetCount * 3;

        for (int k = 0; k < _activeVertexIndices.Length; k++)
        {
            int vIdx = _activeVertexIndices[k];
            Point3D basePt = _basePositions[vIdx];
            double dx = 0.0;
            double dy = 0.0;
            double dz = 0.0;
            int deltaBase = k * stride;

            for (int t = 0; t < _targetCount; t++)
            {
                float w = _scratchWeights[t];
                if (w == 0f)
                    continue;

                int o = deltaBase + t * 3;
                dx += _packedDeltas[o] * w;
                dy += _packedDeltas[o + 1] * w;
                dz += _packedDeltas[o + 2] * w;
            }

            targetPool[vIdx] = new Point3D(basePt.X + dx, basePt.Y + dy, basePt.Z + dz);
        }

        _targetMesh.Positions = targetPool;
    }

    private void SampleWeights(float tSec)
    {
        int n = _times.Length;
        if (n == 1 || tSec <= _times[0])
        {
            Array.Copy(_keyframeWeights, 0, _scratchWeights, 0, _targetCount);
            return;
        }

        int lastIdx = n - 1;
        if (tSec >= _times[lastIdx])
        {
            Array.Copy(_keyframeWeights, lastIdx * _targetCount, _scratchWeights, 0, _targetCount);
            return;
        }

        int hi = Array.BinarySearch(_times, tSec);
        if (hi >= 0)
        {
            Array.Copy(_keyframeWeights, hi * _targetCount, _scratchWeights, 0, _targetCount);
            return;
        }

        hi = ~hi;
        int i0 = Math.Max(0, hi - 1);
        int i1 = Math.Min(lastIdx, i0 + 1);

        if (_isStep || i0 == i1)
        {
            Array.Copy(_keyframeWeights, i0 * _targetCount, _scratchWeights, 0, _targetCount);
            return;
        }

        float t0 = _times[i0];
        float span = _times[i1] - t0;
        float alpha = span > 1e-6f ? (tSec - t0) / span : 0f;
        int off0 = i0 * _targetCount;
        int off1 = i1 * _targetCount;

        for (int k = 0; k < _targetCount; k++)
        {
            float w0 = _keyframeWeights[off0 + k];
            float w1 = _keyframeWeights[off1 + k];
            _scratchWeights[k] = w0 + (w1 - w0) * alpha;
        }
    }
}

/// <summary>
/// Loads and caches external GLB (glTF 2.0) figurine models from Assets/Models folders,
/// supporting multi-core parallel buffer parsing, GPU texture capping, and morph-target animations.
/// </summary>
public static class ChibiModelMeshHelper
{
    private const uint GlbMagic = 0x46546C67; // "glTF"
    private const uint ChunkTypeJson = 0x4E4F534A; // "JSON"
    private const uint ChunkTypeBin = 0x004E4942; // "BIN\0"
    private const int MaxTextureDimension = 1280;
    private const int MaxCachedModels = 2;

    private static readonly object CacheLock = new();
    private static readonly Dictionary<PlayerModelKind, Task<ParsedModelPayload>> CachedPayloads = new();
    private static readonly LinkedList<PlayerModelKind> CacheLruOrder = new();

    private readonly record struct AccessorSpan(int Offset, int Count, int Stride, int ComponentType);
    private readonly record struct TextureSlice(int Offset, int Length);
    private readonly record struct MorphSpec(
        AccessorSpan[] Targets,
        AccessorSpan InputTimes,
        AccessorSpan OutputWeights,
        bool IsStep);
    private readonly record struct PrimitiveSpec(
        AccessorSpan Positions,
        AccessorSpan? Normals,
        AccessorSpan? TexCoords,
        AccessorSpan? Indices,
        TextureSlice? BaseColorTexture,
        bool DoubleSided,
        MorphSpec? Morph);

    private sealed class BuiltPrimitiveData
    {
        public required Point3D[] Positions { get; init; }
        public required Vector3D[]? Normals { get; init; }
        public required Point[]? TexCoords { get; init; }
        public required int[]? Indices { get; init; }
        public required Material Material { get; init; }
        public required bool DoubleSided { get; init; }
        public int[]? ActiveMorphVertices { get; init; }
        public float[]? PackedMorphDeltas { get; init; }
        public float[]? MorphTimes { get; init; }
        public float[]? MorphWeights { get; init; }
        public int MorphTargetCount { get; init; }
        public bool MorphIsStep { get; init; }
    }

    private sealed class ParsedModelPayload
    {
        public Model3DGroup? FrozenStaticGroup { get; init; }
        public BuiltPrimitiveData[]? AnimatedPrimitives { get; init; }
    }

    public static string GetPrimaryFileName(PlayerModelKind kind) => kind switch
    {
        PlayerModelKind.Miku => "miku.glb",
        _ => "dafayu.glb"
    };

    public static string? ResolveModelFilePath(PlayerModelKind kind)
    {
        string primary = GetPrimaryFileName(kind);
        string[] candidateNames = kind == PlayerModelKind.DaFeiYu
            ? [primary, "chibi_model.glb"]
            : [primary];

        string baseDir = AppContext.BaseDirectory;
        string appDataModelsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Watchi M",
            "Models");

        foreach (string fileName in candidateNames)
        {
            string[] directCandidates =
            [
                Path.Combine(baseDir, "Assets", fileName),
                Path.Combine(baseDir, "Models", fileName),
                Path.Combine(appDataModelsDir, fileName)
            ];

            foreach (string path in directCandidates)
            {
                if (File.Exists(path))
                    return path;
            }

            DirectoryInfo? dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 3 && dir?.Parent != null; depth++)
            {
                dir = dir.Parent;
                string parentAsset = Path.Combine(dir.FullName, "Assets", fileName);
                if (File.Exists(parentAsset))
                    return parentAsset;
            }
        }

        return null;
    }

    /// <summary>
    /// Pre-warms heavy disk & buffer parsing off the UI thread (safe to fire-and-forget at startup).
    /// </summary>
    public static Task PrewarmModelAsync(PlayerModelKind kind, CancellationToken cancellationToken = default)
        => GetOrLoadPayloadAsync(kind, cancellationToken);

    /// <summary>
    /// Loads the requested model and instantiates its WPF Visual3D hierarchy on the calling (UI) thread.
    /// </summary>
    public static async Task<LoadedPlayerModel> LoadForViewportAsync(PlayerModelKind kind, CancellationToken cancellationToken = default)
    {
        ParsedModelPayload payload = await GetOrLoadPayloadAsync(kind, cancellationToken);
        if (payload.FrozenStaticGroup != null)
        {
            return new LoadedPlayerModel
            {
                ModelGroup = payload.FrozenStaticGroup,
                MorphAnimations = Array.Empty<MorphAnimationPlayer>()
            };
        }

        BuiltPrimitiveData[] primitives = payload.AnimatedPrimitives!;
        var group = new Model3DGroup();
        var morphPlayers = new List<MorphAnimationPlayer>();

        foreach (BuiltPrimitiveData prim in primitives)
        {
            var poolA = new Point3DCollection(prim.Positions);
            var meshGeom = new MeshGeometry3D
            {
                Positions = poolA,
                Normals = prim.Normals != null ? FreezeAndReturn(new Vector3DCollection(prim.Normals)) : null,
                TextureCoordinates = prim.TexCoords != null ? FreezeAndReturn(new PointCollection(prim.TexCoords)) : null,
                TriangleIndices = prim.Indices != null ? FreezeAndReturn(new Int32Collection(prim.Indices)) : null
            };

            var model = new GeometryModel3D(meshGeom, prim.Material);
            if (prim.DoubleSided)
            {
                model.BackMaterial = prim.Material;
            }
            group.Children.Add(model);

            if (prim.ActiveMorphVertices != null && prim.PackedMorphDeltas != null
                && prim.MorphTimes != null && prim.MorphWeights != null && prim.MorphTargetCount > 0)
            {
                var poolB = new Point3DCollection(prim.Positions);
                morphPlayers.Add(new MorphAnimationPlayer(
                    meshGeom,
                    prim.Positions,
                    poolA,
                    poolB,
                    prim.ActiveMorphVertices,
                    prim.PackedMorphDeltas,
                    prim.MorphTimes,
                    prim.MorphWeights,
                    prim.MorphTargetCount,
                    prim.MorphIsStep));
            }
        }

        return new LoadedPlayerModel
        {
            ModelGroup = group,
            MorphAnimations = morphPlayers
        };
    }

    private static T FreezeAndReturn<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze)
        {
            freezable.Freeze();
        }
        return freezable;
    }

    private static Task<ParsedModelPayload> GetOrLoadPayloadAsync(PlayerModelKind kind, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (CacheLock)
        {
            if (CachedPayloads.TryGetValue(kind, out Task<ParsedModelPayload>? existing)
                && existing is { IsFaulted: false, IsCanceled: false })
            {
                TouchCacheLruLocked(kind);
                return cancellationToken.CanBeCanceled ? existing.WaitAsync(cancellationToken) : existing;
            }

            Task<ParsedModelPayload> task = LoadPayloadFromDiskAsync(kind, cancellationToken);
            if (!cancellationToken.CanBeCanceled)
            {
                CachedPayloads[kind] = task;
                TouchCacheLruLocked(kind);
                EvictOverflowModelsLocked();
            }
            else
            {
                _ = task.ContinueWith(completed =>
                {
                    if (completed.IsCompletedSuccessfully)
                    {
                        lock (CacheLock)
                        {
                            if (!CachedPayloads.ContainsKey(kind))
                            {
                                CachedPayloads[kind] = completed;
                                TouchCacheLruLocked(kind);
                                EvictOverflowModelsLocked();
                            }
                        }
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return task;
        }
    }

    private static void TouchCacheLruLocked(PlayerModelKind kind)
    {
        CacheLruOrder.Remove(kind);
        CacheLruOrder.AddLast(kind);
    }

    private static void EvictOverflowModelsLocked()
    {
        while (CachedPayloads.Count > MaxCachedModels && CacheLruOrder.First is LinkedListNode<PlayerModelKind> oldest)
        {
            CacheLruOrder.RemoveFirst();
            CachedPayloads.Remove(oldest.Value);
        }
    }

    private static async Task<ParsedModelPayload> LoadPayloadFromDiskAsync(PlayerModelKind kind, CancellationToken cancellationToken)
    {
        string expectedName = GetPrimaryFileName(kind);
        string? modelPath = ResolveModelFilePath(kind);
        if (string.IsNullOrEmpty(modelPath))
        {
            throw new FileNotFoundException(
                LocalizationService.Instance.Format("StrModel_NotFound", expectedName),
                expectedName);
        }

        byte[] glbBytes = await File.ReadAllBytesAsync(modelPath, cancellationToken).ConfigureAwait(false);
        return await ParseAndBuildPayloadAsync(glbBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ParsedModelPayload> ParseAndBuildPayloadAsync(byte[] glb, CancellationToken cancellationToken)
    {
        int workerBudget = Math.Clamp(ShaderAccelerationService.Instance.RecommendedBackgroundParallelism, 1, 8);
        List<PrimitiveSpec> specs = await Task.Run(() => ParseGlbSpecs(glb), cancellationToken).ConfigureAwait(false);
        var built = new BuiltPrimitiveData[specs.Count];

        // Cap concurrent primitive builders instead of spawning unbounded nested Parallel.ForEach bursts.
        using var gate = new SemaphoreSlim(workerBudget, workerBudget);
        Task[] tasks = new Task[specs.Count];
        for (int i = 0; i < specs.Count; i++)
        {
            int idx = i;
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    built[idx] = await BuildPrimitiveParallelAsync(glb, specs[idx], workerBudget, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);

        bool hasMorphs = built.Any(b => b.ActiveMorphVertices is { Length: > 0 });
        if (!hasMorphs)
        {
            var group = new Model3DGroup();
            foreach (BuiltPrimitiveData prim in built)
            {
                var meshGeom = new MeshGeometry3D
                {
                    Positions = new Point3DCollection(prim.Positions),
                    Normals = prim.Normals != null ? new Vector3DCollection(prim.Normals) : null,
                    TextureCoordinates = prim.TexCoords != null ? new PointCollection(prim.TexCoords) : null,
                    TriangleIndices = prim.Indices != null ? new Int32Collection(prim.Indices) : null
                };
                meshGeom.Freeze();

                var model = new GeometryModel3D(meshGeom, prim.Material);
                if (prim.DoubleSided)
                {
                    model.BackMaterial = prim.Material;
                }
                model.Freeze();
                group.Children.Add(model);
            }
            group.Freeze();
            return new ParsedModelPayload { FrozenStaticGroup = group };
        }

        return new ParsedModelPayload { AnimatedPrimitives = built };
    }

    private static List<PrimitiveSpec> ParseGlbSpecs(byte[] glb)
    {
        if (glb.Length < 20)
            throw new InvalidDataException("GLB stream is too short.");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(0, 4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(4, 4));
        if (magic != GlbMagic || version != 2)
            throw new InvalidDataException($"Unsupported GLB header: magic=0x{magic:X8}, version={version}.");

        ReadOnlySpan<byte> jsonSpan = default;
        int binOffset = -1;
        int binLength = 0;

        int cursor = 12;
        while (cursor + 8 <= glb.Length)
        {
            int chunkLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(cursor, 4)));
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(cursor + 4, 4));
            cursor += 8;
            if (cursor + chunkLen > glb.Length)
                throw new InvalidDataException("GLB chunk exceeds file length.");

            if (chunkType == ChunkTypeJson)
            {
                jsonSpan = glb.AsSpan(cursor, chunkLen);
            }
            else if (chunkType == ChunkTypeBin)
            {
                binOffset = cursor;
                binLength = chunkLen;
            }
            cursor += chunkLen;
        }

        if (jsonSpan.IsEmpty || binOffset < 0)
            throw new InvalidDataException("GLB missing JSON or BIN chunk.");

        using JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(jsonSpan));
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("accessors", out JsonElement accessors) || accessors.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("bufferViews", out JsonElement bufferViews) || bufferViews.ValueKind != JsonValueKind.Array ||
            !root.TryGetProperty("meshes", out JsonElement meshes) || meshes.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("GLB missing required accessors/bufferViews/meshes arrays.");
        }

        (AccessorSpan Input, AccessorSpan Output, bool IsStep)? weightsAnim =
            FindWeightsAnimationSampler(binOffset, binLength, root, accessors, bufferViews);

        var specs = new List<PrimitiveSpec>();
        foreach (JsonElement meshEl in meshes.EnumerateArray())
        {
            if (!meshEl.TryGetProperty("primitives", out JsonElement primitivesEl) || primitivesEl.ValueKind != JsonValueKind.Array)
                continue;

            foreach (JsonElement prim in primitivesEl.EnumerateArray())
            {
                if (!prim.TryGetProperty("attributes", out JsonElement attrs) ||
                    !attrs.TryGetProperty("POSITION", out JsonElement posAccIdxEl) ||
                    !TryGetArrayElement(accessors, posAccIdxEl.GetInt32(), out JsonElement posAcc))
                {
                    throw new InvalidDataException("GLB primitive missing valid POSITION accessor.");
                }

                AccessorSpan posSpec = GetAccessorSpan(binOffset, binLength, posAcc, bufferViews, 12, expectedComponentType: 5126);

                AccessorSpan? normSpec = null;
                if (attrs.TryGetProperty("NORMAL", out JsonElement normEl) &&
                    TryGetArrayElement(accessors, normEl.GetInt32(), out JsonElement normAcc))
                {
                    normSpec = GetAccessorSpan(binOffset, binLength, normAcc, bufferViews, 12, expectedComponentType: 5126);
                }

                AccessorSpan? uvSpec = null;
                if (attrs.TryGetProperty("TEXCOORD_0", out JsonElement uvEl) &&
                    TryGetArrayElement(accessors, uvEl.GetInt32(), out JsonElement uvAcc))
                {
                    uvSpec = GetAccessorSpan(binOffset, binLength, uvAcc, bufferViews, 8, expectedComponentType: 5126);
                }

                AccessorSpan? idxSpec = null;
                if (prim.TryGetProperty("indices", out JsonElement idxEl))
                {
                    if (!TryGetArrayElement(accessors, idxEl.GetInt32(), out JsonElement idxAcc))
                        throw new InvalidDataException("GLB primitive indices accessor out of range.");

                    int compType = idxAcc.GetProperty("componentType").GetInt32();
                    int elemBytes = compType switch
                    {
                        5121 => 1,
                        5123 => 2,
                        5125 => 4,
                        _ => throw new NotSupportedException($"Unsupported GLB index componentType: {compType}")
                    };
                    idxSpec = GetAccessorSpan(binOffset, binLength, idxAcc, bufferViews, elemBytes);
                }

                MorphSpec? morphSpec = null;
                if (weightsAnim.HasValue && prim.TryGetProperty("targets", out JsonElement targetsEl) && targetsEl.ValueKind == JsonValueKind.Array)
                {
                    var targetList = new List<AccessorSpan>();
                    foreach (JsonElement tgt in targetsEl.EnumerateArray())
                    {
                        if (tgt.TryGetProperty("POSITION", out JsonElement tgtPosEl) &&
                            TryGetArrayElement(accessors, tgtPosEl.GetInt32(), out JsonElement tgtAcc))
                        {
                            targetList.Add(GetAccessorSpan(binOffset, binLength, tgtAcc, bufferViews, 12, expectedComponentType: 5126));
                        }
                    }

                    if (targetList.Count > 0)
                    {
                        morphSpec = new MorphSpec(
                            targetList.ToArray(),
                            weightsAnim.Value.Input,
                            weightsAnim.Value.Output,
                            weightsAnim.Value.IsStep);
                    }
                }

                TextureSlice? texSlice = ExtractBaseColorTextureSlice(binOffset, binLength, root, bufferViews, prim);
                bool doubleSided = IsMaterialDoubleSided(root, prim);
                specs.Add(new PrimitiveSpec(posSpec, normSpec, uvSpec, idxSpec, texSlice, doubleSided, morphSpec));
            }
        }

        return specs;
    }

    private static bool TryGetArrayElement(JsonElement array, int index, out JsonElement element)
    {
        if (array.ValueKind == JsonValueKind.Array && index >= 0 && index < array.GetArrayLength())
        {
            element = array[index];
            return true;
        }
        element = default;
        return false;
    }

    private static (AccessorSpan Input, AccessorSpan Output, bool IsStep)? FindWeightsAnimationSampler(
        int binOffset,
        int binLength,
        JsonElement root,
        JsonElement accessors,
        JsonElement bufferViews)
    {
        if (!root.TryGetProperty("animations", out JsonElement animations) || animations.ValueKind != JsonValueKind.Array || animations.GetArrayLength() == 0)
            return null;

        foreach (JsonElement anim in animations.EnumerateArray())
        {
            if (!anim.TryGetProperty("channels", out JsonElement channels) || channels.ValueKind != JsonValueKind.Array ||
                !anim.TryGetProperty("samplers", out JsonElement samplers) || samplers.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (JsonElement channel in channels.EnumerateArray())
            {
                if (!channel.TryGetProperty("target", out JsonElement target)
                    || !target.TryGetProperty("path", out JsonElement pathEl)
                    || !string.Equals(pathEl.GetString(), "weights", StringComparison.Ordinal)
                    || !channel.TryGetProperty("sampler", out JsonElement samplerIdxEl))
                {
                    continue;
                }

                if (!TryGetArrayElement(samplers, samplerIdxEl.GetInt32(), out JsonElement sampler) ||
                    !sampler.TryGetProperty("input", out JsonElement inIdxEl) ||
                    !sampler.TryGetProperty("output", out JsonElement outIdxEl) ||
                    !TryGetArrayElement(accessors, inIdxEl.GetInt32(), out JsonElement inAcc) ||
                    !TryGetArrayElement(accessors, outIdxEl.GetInt32(), out JsonElement outAcc))
                {
                    continue;
                }

                bool isStep = sampler.TryGetProperty("interpolation", out JsonElement interpEl)
                              && string.Equals(interpEl.GetString(), "STEP", StringComparison.OrdinalIgnoreCase);

                AccessorSpan inputSpan = GetAccessorSpan(binOffset, binLength, inAcc, bufferViews, 4, expectedComponentType: 5126);
                AccessorSpan outputSpan = GetAccessorSpan(binOffset, binLength, outAcc, bufferViews, 4, expectedComponentType: 5126);
                return (inputSpan, outputSpan, isStep);
            }
        }

        return null;
    }

    private static async Task<BuiltPrimitiveData> BuildPrimitiveParallelAsync(byte[] glb, PrimitiveSpec spec, int maxDegree, CancellationToken ct)
    {
        var pOpts = new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = ct };
        Task<(Point3D[] Positions, double Scale)> posTask = Task.Run(() => ReadAndNormalizePositionsParallel(glb, spec.Positions, pOpts), ct);
        Task<Vector3D[]?> normTask = spec.Normals.HasValue
            ? Task.Run<Vector3D[]?>(() => ReadVec3NormalsParallel(glb, spec.Normals.Value, pOpts), ct)
            : Task.FromResult<Vector3D[]?>(null);
        Task<Point[]?> uvTask = spec.TexCoords.HasValue
            ? Task.Run<Point[]?>(() => ReadVec2TexCoordsParallel(glb, spec.TexCoords.Value, pOpts), ct)
            : Task.FromResult<Point[]?>(null);
        Task<int[]?> idxTask = spec.Indices.HasValue
            ? Task.Run<int[]?>(() => ReadTriangleIndicesParallel(glb, spec.Indices.Value, pOpts), ct)
            : Task.FromResult<int[]?>(null);
        Task<Material> matTask = Task.Run(() => CreateMaterialFromSlice(glb, spec.BaseColorTexture), ct);

        await Task.WhenAll(posTask, normTask, uvTask, idxTask, matTask).ConfigureAwait(false);

        (Point3D[] positions, double uniformScale) = posTask.Result;
        int[]? validIndices = ValidateTriangleIndices(idxTask.Result, positions.Length);

        int[]? activeMorphVerts = null;
        float[]? packedDeltas = null;
        float[]? morphTimes = null;
        float[]? morphWeights = null;
        int targetCount = 0;
        bool morphIsStep = false;

        if (spec.Morph is MorphSpec morph)
        {
            targetCount = morph.Targets.Length;
            morphIsStep = morph.IsStep;
            Task<float[]> timesTask = Task.Run(() => ReadFloatScalars(glb, morph.InputTimes), ct);
            Task<float[]> weightsTask = Task.Run(() => ReadFloatScalars(glb, morph.OutputWeights), ct);
            Task<(int[] Indices, float[] Deltas)> deltaTask = Task.Run(() =>
                BuildSparseMorphTableParallel(glb, positions.Length, uniformScale, morph.Targets, pOpts), ct);

            await Task.WhenAll(timesTask, weightsTask, deltaTask).ConfigureAwait(false);
            float[] candidateTimes = timesTask.Result;
            float[] candidateWeights = weightsTask.Result;

            bool timesOrdered = candidateTimes.Length > 0 && IsNonDecreasing(candidateTimes);
            long expectedWeightsLength = (long)candidateTimes.Length * targetCount;
            if (timesOrdered && expectedWeightsLength > 0 && candidateWeights.Length >= expectedWeightsLength)
            {
                morphTimes = candidateTimes;
                morphWeights = candidateWeights;
                (activeMorphVerts, packedDeltas) = deltaTask.Result;
            }
        }

        return new BuiltPrimitiveData
        {
            Positions = positions,
            Normals = normTask.Result,
            TexCoords = uvTask.Result,
            Indices = validIndices,
            Material = matTask.Result,
            DoubleSided = spec.DoubleSided,
            ActiveMorphVertices = activeMorphVerts,
            PackedMorphDeltas = packedDeltas,
            MorphTimes = morphTimes,
            MorphWeights = morphWeights,
            MorphTargetCount = targetCount,
            MorphIsStep = morphIsStep
        };
    }

    private static (int[] Indices, float[] PackedDeltas) BuildSparseMorphTableParallel(
        byte[] glb,
        int vertexCount,
        double uniformScale,
        AccessorSpan[] targets,
        ParallelOptions pOpts)
    {
        int targetCount = targets.Length;
        float scale = (float)uniformScale;
        var isActive = new bool[vertexCount];

        // Bounded parallel scan across vertices to identify only those moved by any morph target.
        Parallel.ForEach(Partitioner.Create(0, vertexCount), pOpts, range =>
        {
            for (int v = range.Item1; v < range.Item2; v++)
            {
                for (int t = 0; t < targetCount; t++)
                {
                    AccessorSpan sp = targets[t];
                    if (v >= sp.Count)
                        continue;

                    int p = sp.Offset + v * sp.Stride;
                    float dx = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p, 4));
                    float dy = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p + 4, 4));
                    float dz = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p + 8, 4));
                    if (dx * dx + dy * dy + dz * dz > 1e-10f)
                    {
                        isActive[v] = true;
                        break;
                    }
                }
            }
        });

        int activeCount = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            if (isActive[v]) activeCount++;
        }

        var activeIndices = new int[activeCount];
        int writeIdx = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            if (isActive[v]) activeIndices[writeIdx++] = v;
        }

        var packedDeltas = new float[activeCount * targetCount * 3];
        int stride = targetCount * 3;
        Parallel.ForEach(Partitioner.Create(0, activeCount), pOpts, range =>
        {
            for (int k = range.Item1; k < range.Item2; k++)
            {
                int v = activeIndices[k];
                int dstBase = k * stride;
                for (int t = 0; t < targetCount; t++)
                {
                    AccessorSpan sp = targets[t];
                    if (v >= sp.Count)
                        continue;

                    int p = sp.Offset + v * sp.Stride;
                    int dst = dstBase + t * 3;
                    packedDeltas[dst] = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p, 4)) * scale;
                    packedDeltas[dst + 1] = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p + 4, 4)) * scale;
                    packedDeltas[dst + 2] = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(p + 8, 4)) * scale;
                }
            }
        });

        return (activeIndices, packedDeltas);
    }

    private static float[] ReadFloatScalars(byte[] glb, AccessorSpan span)
    {
        var arr = new float[span.Count];
        for (int i = 0; i < span.Count; i++)
        {
            arr[i] = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(span.Offset + i * span.Stride, 4));
        }
        return arr;
    }

    private static bool IsNonDecreasing(float[] values)
    {
        for (int i = 1; i < values.Length; i++)
        {
            if (float.IsNaN(values[i]) || float.IsNaN(values[i - 1]) || values[i] < values[i - 1])
                return false;
        }
        return values.Length > 0 && !float.IsNaN(values[0]);
    }

    private static int[]? ValidateTriangleIndices(int[]? indices, int vertexCount)
    {
        if (indices == null || indices.Length == 0 || vertexCount <= 0)
            return null;

        bool hasOutOfBounds = false;
        for (int i = 0; i < indices.Length; i++)
        {
            if ((uint)indices[i] >= (uint)vertexCount)
            {
                hasOutOfBounds = true;
                break;
            }
        }

        if (!hasOutOfBounds)
            return indices;

        var filtered = new List<int>(indices.Length);
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            int a = indices[i];
            int b = indices[i + 1];
            int c = indices[i + 2];
            if ((uint)a < (uint)vertexCount && (uint)b < (uint)vertexCount && (uint)c < (uint)vertexCount)
            {
                filtered.Add(a);
                filtered.Add(b);
                filtered.Add(c);
            }
        }

        return filtered.Count >= 3 ? filtered.ToArray() : null;
    }

    private static AccessorSpan GetAccessorSpan(
        int binOffset,
        int binLength,
        JsonElement accessor,
        JsonElement bufferViews,
        int defaultElementBytes,
        int? expectedComponentType = null)
    {
        if (!accessor.TryGetProperty("bufferView", out JsonElement viewIdxEl) ||
            !TryGetArrayElement(bufferViews, viewIdxEl.GetInt32(), out JsonElement view))
        {
            throw new InvalidDataException("GLB accessor references invalid bufferView.");
        }

        int viewOffset = view.TryGetProperty("byteOffset", out JsonElement vo) ? vo.GetInt32() : 0;
        int accOffset = accessor.TryGetProperty("byteOffset", out JsonElement ao) ? ao.GetInt32() : 0;
        int stride = view.TryGetProperty("byteStride", out JsonElement bs) ? bs.GetInt32() : defaultElementBytes;
        int count = accessor.GetProperty("count").GetInt32();
        int compType = accessor.GetProperty("componentType").GetInt32();

        if (expectedComponentType.HasValue && compType != expectedComponentType.Value)
            throw new NotSupportedException($"Unsupported GLB attribute componentType: {compType}");

        if (viewOffset < 0 || accOffset < 0 || stride < defaultElementBytes || count < 0)
            throw new InvalidDataException("GLB accessor contains negative or invalid stride/offset.");

        long absOffsetLong = (long)binOffset + viewOffset + accOffset;
        long binEndLong = (long)binOffset + binLength;
        long requiredEndLong = count > 0
            ? absOffsetLong + (count - 1L) * stride + defaultElementBytes
            : absOffsetLong;

        if (absOffsetLong < binOffset || requiredEndLong > binEndLong || absOffsetLong > int.MaxValue)
            throw new InvalidDataException("GLB accessor out of BIN chunk bounds.");

        return new AccessorSpan((int)absOffsetLong, count, stride, compType);
    }

    private static (Point3D[] Positions, double Scale) ReadAndNormalizePositionsParallel(byte[] glb, AccessorSpan span, ParallelOptions pOpts)
    {
        int count = span.Count;
        var result = new Point3D[count];
        if (count == 0)
            return (result, 1.0);

        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
        object boundsLock = new();

        Parallel.ForEach(
            Partitioner.Create(0, count),
            pOpts,
            () => (minX: double.PositiveInfinity, maxX: double.NegativeInfinity,
                   minY: double.PositiveInfinity, maxY: double.NegativeInfinity,
                   minZ: double.PositiveInfinity, maxZ: double.NegativeInfinity),
            (range, _, local) =>
            {
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    int pos = span.Offset + i * span.Stride;
                    float x = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos, 4));
                    float y = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos + 4, 4));
                    float z = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos + 8, 4));

                    result[i] = new Point3D(x, y, z);
                    if (x < local.minX) local.minX = x;
                    if (x > local.maxX) local.maxX = x;
                    if (y < local.minY) local.minY = y;
                    if (y > local.maxY) local.maxY = y;
                    if (z < local.minZ) local.minZ = z;
                    if (z > local.maxZ) local.maxZ = z;
                }
                return local;
            },
            local =>
            {
                lock (boundsLock)
                {
                    if (local.minX < minX) minX = local.minX;
                    if (local.maxX > maxX) maxX = local.maxX;
                    if (local.minY < minY) minY = local.minY;
                    if (local.maxY > maxY) maxY = local.maxY;
                    if (local.minZ < minZ) minZ = local.minZ;
                    if (local.maxZ > maxZ) maxZ = local.maxZ;
                }
            });

        double centerX = (minX + maxX) * 0.5;
        double centerY = (minY + maxY) * 0.5;
        double centerZ = (minZ + maxZ) * 0.5;
        double spanY = Math.Max(0.001, maxY - minY);
        double uniformScale = 2.24 / spanY;

        Parallel.ForEach(Partitioner.Create(0, count), pOpts, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
            {
                Point3D p = result[i];
                result[i] = new Point3D(
                    (p.X - centerX) * uniformScale,
                    (p.Y - centerY) * uniformScale,
                    (p.Z - centerZ) * uniformScale);
            }
        });

        return (result, uniformScale);
    }

    private static Vector3D[] ReadVec3NormalsParallel(byte[] glb, AccessorSpan span, ParallelOptions pOpts)
    {
        var result = new Vector3D[span.Count];
        Parallel.ForEach(Partitioner.Create(0, span.Count), pOpts, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
            {
                int pos = span.Offset + i * span.Stride;
                float nx = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos, 4));
                float ny = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos + 4, 4));
                float nz = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos + 8, 4));
                result[i] = new Vector3D(nx, ny, nz);
            }
        });
        return result;
    }

    private static Point[] ReadVec2TexCoordsParallel(byte[] glb, AccessorSpan span, ParallelOptions pOpts)
    {
        var result = new Point[span.Count];
        Parallel.ForEach(Partitioner.Create(0, span.Count), pOpts, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
            {
                int pos = span.Offset + i * span.Stride;
                float u = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos, 4));
                float v = BinaryPrimitives.ReadSingleLittleEndian(glb.AsSpan(pos + 4, 4));
                result[i] = new Point(u, v);
            }
        });
        return result;
    }

    private static int[] ReadTriangleIndicesParallel(byte[] glb, AccessorSpan span, ParallelOptions pOpts)
    {
        var result = new int[span.Count];
        Parallel.ForEach(Partitioner.Create(0, span.Count), pOpts, range =>
        {
            for (int i = range.Item1; i < range.Item2; i++)
            {
                int pos = span.Offset + i * span.Stride;
                result[i] = span.ComponentType switch
                {
                    5121 => glb[pos],
                    5123 => BinaryPrimitives.ReadUInt16LittleEndian(glb.AsSpan(pos, 2)),
                    5125 => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(pos, 4))),
                    _ => 0
                };
            }
        });
        return result;
    }

    private static bool IsMaterialDoubleSided(JsonElement root, JsonElement prim)
    {
        if (!prim.TryGetProperty("material", out JsonElement matIdxEl)
            || !root.TryGetProperty("materials", out JsonElement materials)
            || !TryGetArrayElement(materials, matIdxEl.GetInt32(), out JsonElement mat))
        {
            return false;
        }

        return mat.TryGetProperty("doubleSided", out JsonElement ds)
               && ds.ValueKind == JsonValueKind.True;
    }

    private static TextureSlice? ExtractBaseColorTextureSlice(
        int binOffset,
        int binLength,
        JsonElement root,
        JsonElement bufferViews,
        JsonElement prim)
    {
        if (!prim.TryGetProperty("material", out JsonElement matIdxEl)
            || !root.TryGetProperty("materials", out JsonElement materials)
            || !root.TryGetProperty("textures", out JsonElement textures)
            || !root.TryGetProperty("images", out JsonElement images)
            || !TryGetArrayElement(materials, matIdxEl.GetInt32(), out JsonElement mat))
        {
            return null;
        }

        if (!mat.TryGetProperty("pbrMetallicRoughness", out JsonElement pbr)
            || !pbr.TryGetProperty("baseColorTexture", out JsonElement baseTex)
            || !baseTex.TryGetProperty("index", out JsonElement texIdxEl))
        {
            return null;
        }

        if (!TryGetArrayElement(textures, texIdxEl.GetInt32(), out JsonElement texEl)
            || !texEl.TryGetProperty("source", out JsonElement imgIdxEl)
            || !TryGetArrayElement(images, imgIdxEl.GetInt32(), out JsonElement imgEl))
        {
            return null;
        }

        if (!imgEl.TryGetProperty("bufferView", out JsonElement imgViewEl)
            || !TryGetArrayElement(bufferViews, imgViewEl.GetInt32(), out JsonElement view))
        {
            return null;
        }

        int viewOffset = view.TryGetProperty("byteOffset", out JsonElement vo) ? vo.GetInt32() : 0;
        int viewLen = view.GetProperty("byteLength").GetInt32();
        if (viewOffset < 0 || viewLen <= 0)
            return null;

        long absOffsetLong = (long)binOffset + viewOffset;
        long binEndLong = (long)binOffset + binLength;
        if (absOffsetLong < binOffset || absOffsetLong + viewLen > binEndLong || absOffsetLong > int.MaxValue)
            return null;

        return new TextureSlice((int)absOffsetLong, viewLen);
    }

    private static Material CreateMaterialFromSlice(byte[] glb, TextureSlice? slice)
    {
        if (slice is TextureSlice tex)
        {
            try
            {
                int pixelW = 0;
                int pixelH = 0;
                try
                {
                    using var probeStream = new MemoryStream(glb, tex.Offset, tex.Length, writable: false);
                    var decoder = BitmapDecoder.Create(probeStream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (decoder.Frames.Count > 0)
                    {
                        pixelW = decoder.Frames[0].PixelWidth;
                        pixelH = decoder.Frames[0].PixelHeight;
                    }
                }
                catch
                {
                    // Fall back to full decode if header probe fails.
                }

                using var imgStream = new MemoryStream(glb, tex.Offset, tex.Length, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = imgStream;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                if (Math.Max(pixelW, pixelH) > MaxTextureDimension)
                {
                    if (pixelW >= pixelH)
                        bmp.DecodePixelWidth = MaxTextureDimension;
                    else
                        bmp.DecodePixelHeight = MaxTextureDimension;
                }
                bmp.EndInit();
                bmp.Freeze();

                var brush = new ImageBrush(bmp)
                {
                    Viewport = new Rect(0, 0, 1, 1),
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, 1, 1),
                    ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                    Stretch = Stretch.Fill
                };
                brush.Freeze();

                var texMat = new DiffuseMaterial(brush);
                texMat.Freeze();
                return texMat;
            }
            catch
            {
                // Corrupt embedded texture falls back cleanly to solid diffuse material.
            }
        }

        var fallbackBrush = new SolidColorBrush(Color.FromRgb(220, 228, 242));
        fallbackBrush.Freeze();
        var fallbackMat = new DiffuseMaterial(fallbackBrush);
        fallbackMat.Freeze();
        return fallbackMat;
    }
}
