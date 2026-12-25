using System.Collections.Concurrent;
using System.Diagnostics;
using CUE4Parse.UE4.AssetRegistry.Objects;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion.Animations;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Formats.Animations;
using CUE4Parse_Conversion.Formats.Meshes;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Writers.ActorX.Structs.Animations;
using FortnitePorting.CUE4Parse.Extensions;
using FortnitePorting.CUE4Parse.Models.Fortnite.AnimNotifies;
using Newtonsoft.Json;

namespace EmoteExtractor;

internal sealed class Rot3Record
{
    public float Pitch { get; set; }
    public float Yaw { get; set; }
    public float Roll { get; set; }
}

internal sealed class PropAnimSectionRecord
{
    public string SectionName { get; set; } = "";
    public string? NextSectionName { get; set; }
    public string SequenceName { get; set; } = "";
    public string SequencePath { get; set; } = "";
    public string? PsaPath { get; set; }
    public float Time { get; set; }
    public float Length { get; set; }
    public bool Loops { get; set; }
}

internal sealed class EmotePropRecord
{
    public string PropName { get; set; } = "";
    public string PropType { get; set; } = "";
    public string MeshObjectPath { get; set; } = "";
    public string? GlbPath { get; set; }
    public string? PskPath { get; set; }
    public string SocketName { get; set; } = "";
    public Vec3Record LocationOffset { get; set; } = new();
    public Rot3Record RotationOffset { get; set; } = new();
    public Vec3Record Scale { get; set; } = new() { X = 1, Y = 1, Z = 1 };
    public bool InheritScale { get; set; }
    public float StartTime { get; set; }
    public float Duration { get; set; }
    public List<PropAnimSectionRecord> AnimSections { get; set; } = [];
}

internal sealed class MontageSectionGraphEntry
{
    public string SectionName { get; set; } = "";
    public string? NextSectionName { get; set; }
    public float StartTime { get; set; }
    public float Length { get; set; }
    public bool LoopsToSelf { get; set; }
}

internal sealed class VariantMontageMetaRecord
{
    public bool Loops { get; set; }
    public string LoopType { get; set; } = "one_shot";
    public float MontageLengthSeconds { get; set; }
    public float IntroDurationSeconds { get; set; }
    public float LoopDurationSeconds { get; set; }
    public bool HasIntro { get; set; }
    public bool HasOutro { get; set; }
    public bool EnableAutoBlendOut { get; set; } = true;
    public float BlendInTime { get; set; }
    public float BlendOutTime { get; set; }
    public List<MontageSectionGraphEntry> SectionGraph { get; set; } = [];
    public List<EmotePropRecord> Props { get; set; } = [];
}

internal sealed class EmoteExtendedMetaRecord
{
    public string? Rarity { get; set; }
    public string? Series { get; set; }
    public int? Season { get; set; }
    public string? SetTag { get; set; }
    public string? Source { get; set; }
    public int PreviewLoops { get; set; }
    public float PreviewLength { get; set; }
    public float EmoteCooldownSecs { get; set; }
    public bool HolsterWeapon { get; set; }
    public bool JumpCancelsEmote { get; set; }
    public bool UsesSecondaryFireInput { get; set; }
    public bool IncludeAudioWithAnimDuration { get; set; }
    public bool Loops { get; set; }
    public string LoopType { get; set; } = "one_shot";
    public float TotalDurationSeconds { get; set; }
    public float IntroDurationSeconds { get; set; }
    public float LoopDurationSeconds { get; set; }
    public bool HasIntro { get; set; }
    public bool HasOutro { get; set; }
    public bool HasProps { get; set; }
    public int PropCount { get; set; }
}

internal sealed class EmotePropsAndMetaEntry
{
    public string Id { get; set; } = "";
    public EmoteExtendedMetaRecord ExtendedMeta { get; set; } = new();
    public Dictionary<string, VariantMontageMetaRecord> Variants { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class PropsAndMetaExtractor
{
    public static async Task<int> RunAsync(
        OnDemandFileProvider provider,
        List<FPartialAssetData> emoteAssets,
        string fortniteVersion,
        string manifestVersion,
        string outDir,
        string? sshTarget,
        string? sshDest,
        string? batchTag,
        int concurrency,
        long flushMb,
        bool resume,
        Stopwatch swTotal)
    {
        // Crucial: allow CUE4Parse to load textures referenced by prop materials so GLB embeds them
        provider.SkipReferencedTextures = false;

        var useRemote = !string.IsNullOrWhiteSpace(sshTarget) && !string.IsNullOrWhiteSpace(sshDest);
        Directory.CreateDirectory(Path.Combine(outDir, "props"));

        var remoteExistingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (useRemote)
        {
            Program.RunShell($"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"mkdir -p '{sshDest}/props'\"");
            if (resume)
            {
                var existingList = Program.RunShellCapture(
                    $"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"find '{sshDest}/props' -type f \\( -name '*.glb' -o -name '*.psk' -o -name '*.psa' \\) -size +0c -printf 'props/%P\\n'\"");
                foreach (var line in existingList.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    remoteExistingFiles.Add(line);
                Console.WriteLine($"[Remote][Props] Found {remoteExistingFiles.Count} existing prop files on remote");
            }
        }

        var glbOptions = new ExportOptions(
            meshFormat: EMeshFormat.Gltf2,
            naniteMeshFormat: ENaniteMeshFormat.NoNanite,
            meshQuality: EMeshQuality.Highest,
            textureFormat: ETextureFormat.Png,
            exportMorphTargets: true,
            exportMaterials: true);

        var pskOptions = new ExportOptions(
            meshFormat: EMeshFormat.ActorX,
            naniteMeshFormat: ENaniteMeshFormat.NoNanite,
            meshQuality: EMeshQuality.Highest,
            textureFormat: ETextureFormat.Png,
            exportMorphTargets: true,
            exportMaterials: false);

        var actorXMesh = new ActorXMeshFormat();
        var actorXAnim = new ActorXAnimFormat();

        var stageRwLock = new ReaderWriterLockSlim();
        var exportedGlbs = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exportedPsks = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exportedPropAnims = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fileWriteLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var entries = new ConcurrentBag<EmotePropsAndMetaEntry>();
        var errors = new ConcurrentBag<ExtractionError>();

        long stagedBytes = 0;
        long totalUploadedBytes = 0;
        var flushInProgress = 0;
        var flushThresholdBytes = flushMb * 1024L * 1024L;
        var processedCount = 0;
        var emotesWithProps = 0;
        var loopingEmotes = 0;
        var oneShotEmotes = 0;

        void FlushPropsToNas(bool force)
        {
            if (!useRemote) return;
            if (Interlocked.CompareExchange(ref flushInProgress, 1, 0) != 0)
                return;
            try
            {
                if (!force && Interlocked.Read(ref stagedBytes) < flushThresholdBytes)
                    return;

                stageRwLock.EnterWriteLock();
                try
                {
                    var currentStaged = Interlocked.Read(ref stagedBytes);
                    if (currentStaged > 0 || force)
                    {
                        var propFiles = Directory.EnumerateFiles(Path.Combine(outDir, "props"), "*", SearchOption.AllDirectories)
                            .Where(f => f.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".psk", StringComparison.OrdinalIgnoreCase)
                                     || f.EndsWith(".psa", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (propFiles.Count > 0)
                        {
                            var swFlush = Stopwatch.StartNew();
                            var cmd = $"COPYFILE_DISABLE=1 tar -cf - -C '{outDir}' props | gzip -1 | ssh -o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 {sshTarget} \"tar -xzf - -C '{sshDest}'\"";
                            Exception? flushEx = null;
                            for (var attempt = 1; attempt <= 5; attempt++)
                            {
                                try
                                {
                                    Program.RunShell(cmd);
                                    flushEx = null;
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    flushEx = ex;
                                    Console.WriteLine($"[NAS][Props][WARN] Flush attempt {attempt}/5 failed: {ex.Message}");
                                    Thread.Sleep(3000 * attempt);
                                }
                            }
                            if (flushEx is not null) throw flushEx;

                            foreach (var f in propFiles) File.Delete(f);
                            Interlocked.Add(ref totalUploadedBytes, currentStaged);
                            Interlocked.Exchange(ref stagedBytes, 0);
                            Console.WriteLine($"[NAS][Props] Flushed {propFiles.Count} files ({currentStaged / (1024.0 * 1024.0):F1} MB raw) in {swFlush.Elapsed.TotalSeconds:F1}s (total: {Interlocked.Read(ref totalUploadedBytes) / (1024.0 * 1024.0):F1} MB)");
                        }
                    }
                }
                finally
                {
                    stageRwLock.ExitWriteLock();
                }
            }
            finally
            {
                Interlocked.Exchange(ref flushInProgress, 0);
            }
        }

        await Parallel.ForEachAsync(emoteAssets, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (assetData, ct) =>
        {
            var emoteId = assetData.AssetName.Text;
            var objPath = assetData.ObjectPath;
            try
            {
                UObject? emoteObj = null;
                Exception? lastLoadEx = null;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        emoteObj = provider.LoadPackageObject(objPath);
                        lastLoadEx = null;
                        break;
                    }
                    catch (KeyNotFoundException knf)
                    {
                        lastLoadEx = knf;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastLoadEx = ex;
                        if (attempt < 3) await Task.Delay(500 * attempt, ct);
                    }
                }

                if (lastLoadEx is not null || emoteObj is null)
                {
                    errors.Add(new ExtractionError
                    {
                        EmoteId = emoteId,
                        ObjectPath = objPath,
                        Stage = "LoadEmote",
                        Message = lastLoadEx?.Message ?? "Null emote object"
                    });
                    return;
                }

                var tags = ExtractTags(emoteObj);
                var extMeta = ExtractItemExtendedMeta(emoteObj, tags);
                var montages = Program.CollectAllMontages(emoteObj);
                var entry = new EmotePropsAndMetaEntry { Id = emoteId, ExtendedMeta = extMeta };

                var anyProps = false;
                var uniquePropMeshesInEmote = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (label, montage) in montages)
                {
                    var vMeta = AnalyzeMontageLoopAndMeta(montage);

                    // Collect all SpawnProp notifies from montage and its sequences
                    var notifies = CollectAllNotifies(montage);
                    var seenPropInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var notify in notifies)
                    {
                        UObject? stateObj;
                        try { stateObj = notify.NotifyStateClass?.Load(); }
                        catch { continue; }

                        if (stateObj is not FortAnimNotifyState_SpawnProp propNotify)
                            continue;

                        var staticMesh = propNotify.StaticMeshProp;
                        var skelMesh = propNotify.SkeletalMeshProp;
                        if (staticMesh is null && skelMesh is null)
                            continue;

                        var meshObj = (UObject?)staticMesh ?? skelMesh!;
                        var meshPath = meshObj.GetPathName();
                        var socket = propNotify.SocketName.IsNone ? "" : propNotify.SocketName.Text;
                        var startTime = notify.GetTime() + notify.TriggerTimeOffset;
                        var duration = notify.Duration;
                        var instKey = $"{meshPath}|{socket}|{startTime:F3}|{duration:F3}";
                        if (!seenPropInstances.Add(instKey)) continue;

                        string? glbRel = null;
                        string? pskRel = null;
                        try
                        {
                            if (staticMesh is not null)
                            {
                                var (rel, bytes) = ExportStaticMeshGlb(
                                    staticMesh, outDir, glbOptions, resume,
                                    remoteExistingFiles, exportedGlbs, fileWriteLocks, stageRwLock);
                                glbRel = rel;
                                if (bytes > 0) Interlocked.Add(ref stagedBytes, bytes);
                            }
                            else if (skelMesh is not null)
                            {
                                var (rel, bytes) = ExportSkeletalMeshGlb(
                                    skelMesh, outDir, glbOptions, resume,
                                    remoteExistingFiles, exportedGlbs, fileWriteLocks, stageRwLock);
                                glbRel = rel;
                                if (bytes > 0) Interlocked.Add(ref stagedBytes, bytes);
                            }
                        }
                        catch (Exception meshEx)
                        {
                            if (errors.Count < 20)
                                Console.WriteLine($"[ERR][PropGLB] {emoteId} ({meshObj.Name}): {meshEx.Message}");
                            errors.Add(new ExtractionError
                            {
                                EmoteId = emoteId,
                                ObjectPath = meshPath,
                                Stage = $"ExportPropGlb({label})",
                                Message = meshEx.Message
                            });
                        }

                        // Export prop animations (and matching .psk skeleton/mesh for skeletal animated props)
                        var propAnims = new List<PropAnimSectionRecord>();
                        if (skelMesh is not null)
                        {
                            var propMontage = propNotify.SkeletalMeshPropMontage ?? propNotify.SkeletalMeshPropAnimationMontage;
                            var propSeq = propNotify.SkeletalMeshPropAnimation;
                            if (propMontage is not null || propSeq is not null)
                            {
                                try
                                {
                                    var (pRel, pBytes) = ExportSkeletalMeshPsk(
                                        skelMesh, outDir, actorXMesh, pskOptions, resume,
                                        remoteExistingFiles, exportedPsks, fileWriteLocks, stageRwLock);
                                    pskRel = pRel;
                                    if (pBytes > 0) Interlocked.Add(ref stagedBytes, pBytes);
                                }
                                catch (Exception pskEx)
                                {
                                    errors.Add(new ExtractionError
                                    {
                                        EmoteId = emoteId,
                                        ObjectPath = meshPath,
                                        Stage = $"ExportPropPsk({label})",
                                        Message = pskEx.Message
                                    });
                                }

                                if (propMontage is not null)
                                {
                                    var propSections = CollectSimpleMontageSections(propMontage);
                                    foreach (var ps in propSections)
                                    {
                                        string? psaRel = null;
                                        try
                                        {
                                            var (aRel, aBytes) = ExportPropAnimPsa(
                                                ps.Sequence, outDir, actorXAnim, pskOptions, resume,
                                                remoteExistingFiles, exportedPropAnims, fileWriteLocks, stageRwLock);
                                            psaRel = aRel;
                                            if (aBytes > 0) Interlocked.Add(ref stagedBytes, aBytes);
                                        }
                                        catch (Exception aEx)
                                        {
                                            errors.Add(new ExtractionError
                                            {
                                                EmoteId = emoteId,
                                                ObjectPath = ps.Sequence.GetPathName(),
                                                Stage = $"ExportPropAnim({label})",
                                                Message = aEx.Message
                                            });
                                        }

                                        propAnims.Add(new PropAnimSectionRecord
                                        {
                                            SectionName = ps.SectionName,
                                            NextSectionName = ps.NextSectionName,
                                            SequenceName = ps.Sequence.Name,
                                            SequencePath = ps.Sequence.GetPathName(),
                                            PsaPath = psaRel,
                                            Time = ps.StartTime,
                                            Length = ps.Sequence.SequenceLength,
                                            Loops = ps.Loops
                                        });
                                    }
                                }
                                else if (propSeq is not null)
                                {
                                    string? psaRel = null;
                                    try
                                    {
                                        var (aRel, aBytes) = ExportPropAnimPsa(
                                            propSeq, outDir, actorXAnim, pskOptions, resume,
                                            remoteExistingFiles, exportedPropAnims, fileWriteLocks, stageRwLock);
                                        psaRel = aRel;
                                        if (aBytes > 0) Interlocked.Add(ref stagedBytes, aBytes);
                                    }
                                    catch (Exception aEx)
                                    {
                                        errors.Add(new ExtractionError
                                        {
                                            EmoteId = emoteId,
                                            ObjectPath = propSeq.GetPathName(),
                                            Stage = $"ExportPropAnim({label})",
                                            Message = aEx.Message
                                        });
                                    }

                                    propAnims.Add(new PropAnimSectionRecord
                                    {
                                        SectionName = "Default",
                                        NextSectionName = null,
                                        SequenceName = propSeq.Name,
                                        SequencePath = propSeq.GetPathName(),
                                        PsaPath = psaRel,
                                        Time = 0,
                                        Length = propSeq.SequenceLength,
                                        Loops = false
                                    });
                                }
                            }
                        }

                        vMeta.Props.Add(new EmotePropRecord
                        {
                            PropName = meshObj.Name,
                            PropType = staticMesh is not null ? "StaticMesh" : "SkeletalMesh",
                            MeshObjectPath = meshPath,
                            GlbPath = glbRel,
                            PskPath = pskRel,
                            SocketName = socket,
                            LocationOffset = new Vec3Record { X = propNotify.LocationOffset.X, Y = propNotify.LocationOffset.Y, Z = propNotify.LocationOffset.Z },
                            RotationOffset = new Rot3Record { Pitch = propNotify.RotationOffset.Pitch, Yaw = propNotify.RotationOffset.Yaw, Roll = propNotify.RotationOffset.Roll },
                            Scale = new Vec3Record { X = propNotify.Scale.X, Y = propNotify.Scale.Y, Z = propNotify.Scale.Z },
                            InheritScale = propNotify.bInheritScale,
                            StartTime = startTime,
                            Duration = duration,
                            AnimSections = propAnims
                        });

                        anyProps = true;
                        uniquePropMeshesInEmote.Add(meshPath);
                    }

                    entry.Variants[label] = vMeta;
                }

                // Summarize emote-level loop/duration from primary variant (prefer Male Medium -> Female Medium -> first)
                var primaryVar = entry.Variants.TryGetValue("Male Medium", out var mm) ? mm
                    : entry.Variants.TryGetValue("Female Medium", out var fm) ? fm
                    : entry.Variants.Values.FirstOrDefault();

                if (primaryVar is not null)
                {
                    extMeta.Loops = primaryVar.Loops;
                    extMeta.LoopType = primaryVar.LoopType;
                    extMeta.TotalDurationSeconds = primaryVar.MontageLengthSeconds;
                    extMeta.IntroDurationSeconds = primaryVar.IntroDurationSeconds;
                    extMeta.LoopDurationSeconds = primaryVar.LoopDurationSeconds;
                    extMeta.HasIntro = primaryVar.HasIntro;
                    extMeta.HasOutro = primaryVar.HasOutro;
                }

                extMeta.HasProps = anyProps;
                extMeta.PropCount = uniquePropMeshesInEmote.Count;

                if (anyProps) Interlocked.Increment(ref emotesWithProps);
                if (extMeta.Loops) Interlocked.Increment(ref loopingEmotes);
                else if (primaryVar is not null) Interlocked.Increment(ref oneShotEmotes);

                entries.Add(entry);
            }
            catch (Exception ex)
            {
                errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "ProcessPropsAndMeta", Message = ex.Message });
            }
            finally
            {
                var done = Interlocked.Increment(ref processedCount);
                if (Interlocked.Read(ref stagedBytes) >= flushThresholdBytes)
                    FlushPropsToNas(force: false);

                if (done % 50 == 0 || done == emoteAssets.Count)
                {
                    Console.WriteLine($"[PropsMeta] {done}/{emoteAssets.Count} | withProps: {emotesWithProps} | glb: {exportedGlbs.Count} | propPsk: {exportedPsks.Count} | propPsa: {exportedPropAnims.Count} | loop/oneshot: {loopingEmotes}/{oneShotEmotes} | errors: {errors.Count} | elapsed: {swTotal.Elapsed:hh\\:mm\\:ss}");
                }
            }

            await ValueTask.CompletedTask;
        });

        FlushPropsToNas(force: true);

        var sortedEntries = entries.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var sortedErrors = errors.OrderBy(e => e.EmoteId, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Stage).ToList();

        var suffix = string.IsNullOrWhiteSpace(batchTag) ? "" : $".{batchTag}";
        var outIdxPath = Path.Combine(outDir, $"props_meta{suffix}.json");
        var outErrPath = Path.Combine(outDir, $"props_errors{suffix}.json");

        var payload = new
        {
            fortniteVersion,
            manifestVersion,
            extractedAtUtc = DateTime.UtcNow.ToString("O"),
            stats = new
            {
                emotesScanned = emoteAssets.Count,
                emotesWithProps,
                loopingEmotes,
                oneShotEmotes,
                uniquePropGlbFiles = exportedGlbs.Count,
                uniquePropPskFiles = exportedPsks.Count,
                uniquePropPsaFiles = exportedPropAnims.Count,
                errorCount = sortedErrors.Count
            },
            emotes = sortedEntries
        };

        await File.WriteAllTextAsync(outIdxPath, JsonConvert.SerializeObject(payload, Formatting.Indented));
        await File.WriteAllTextAsync(outErrPath, JsonConvert.SerializeObject(sortedErrors, Formatting.Indented));

        Console.WriteLine();
        Console.WriteLine($"[PropsMeta][Done] Elapsed: {swTotal.Elapsed}");
        Console.WriteLine($"  Emotes scanned:       {emoteAssets.Count}");
        Console.WriteLine($"  Emotes with props:    {emotesWithProps}");
        Console.WriteLine($"  Looping emotes:       {loopingEmotes}");
        Console.WriteLine($"  One-shot emotes:      {oneShotEmotes}");
        Console.WriteLine($"  Unique prop .glb:     {exportedGlbs.Count}");
        Console.WriteLine($"  Unique prop .psk:     {exportedPsks.Count}");
        Console.WriteLine($"  Unique prop .psa:     {exportedPropAnims.Count}");
        Console.WriteLine($"  Errors:               {sortedErrors.Count}");

        return 0;
    }

    private static List<string> ExtractTags(UObject emoteObj)
    {
        var result = new List<string>();
        var tags = emoteObj.GetOrDefault<CUE4Parse.UE4.Objects.GameplayTags.FGameplayTagContainer?>("GameplayTags");
        tags ??= emoteObj.GetDataListItem<CUE4Parse.UE4.Objects.GameplayTags.FGameplayTagContainer?>("Tags");
        if (tags?.GameplayTags is { Length: > 0 } arr)
        {
            foreach (var t in arr)
                result.Add(t.TagName.Text);
        }
        return result;
    }

    private static EmoteExtendedMetaRecord ExtractItemExtendedMeta(UObject obj, List<string> tags)
    {
        // Rarity
        string? rarity = null;
        if (obj.TryGetValue(out FName rarityName, "Rarity") && !rarityName.IsNone)
        {
            var raw = rarityName.Text;
            rarity = raw.Contains("::") ? raw[(raw.LastIndexOf("::", StringComparison.Ordinal) + 2)..] : raw;
        }
        else if (obj.GetDataListItem<FName?>("Rarity") is { } dlRarity && !dlRarity.IsNone)
        {
            var raw = dlRarity.Text;
            rarity = raw.Contains("::") ? raw[(raw.LastIndexOf("::", StringComparison.Ordinal) + 2)..] : raw;
        }

        // Series (e.g., IconSeries, MarvelSeries, GamingLegendsSeries)
        string? series = null;
        var seriesObj = obj.GetOrDefault<UObject?>("Series") ?? obj.GetDataListItem<UObject?>("Series");
        if (seriesObj is not null)
            series = seriesObj.GetAnyOrDefault<FText?>("DisplayName")?.Text ?? seriesObj.Name;

        // Season, Set, Source from GameplayTags
        int? season = null;
        string? setTag = null;
        string? source = null;
        foreach (var tag in tags)
        {
            if (season is null && tag.StartsWith("Cosmetics.Filter.Season.", StringComparison.OrdinalIgnoreCase))
            {
                var part = tag["Cosmetics.Filter.Season.".Length..];
                if (int.TryParse(part, out var sNum)) season = sNum;
            }
            else if (setTag is null && tag.StartsWith("Cosmetics.Set.", StringComparison.OrdinalIgnoreCase))
            {
                setTag = tag["Cosmetics.Set.".Length..];
            }
            else if (source is null && tag.StartsWith("Cosmetics.Source.", StringComparison.OrdinalIgnoreCase))
            {
                source = tag["Cosmetics.Source.".Length..];
            }
        }

        return new EmoteExtendedMetaRecord
        {
            Rarity = rarity,
            Series = series,
            Season = season,
            SetTag = setTag,
            Source = source,
            PreviewLoops = obj.GetOrDefault("PreviewLoops", 0),
            PreviewLength = obj.GetOrDefault("PreviewLength", 0.0f),
            EmoteCooldownSecs = obj.GetOrDefault("EmoteCooldownSecs", 0.0f),
            HolsterWeapon = obj.GetOrDefault("bHolsterWeapon", false),
            JumpCancelsEmote = obj.GetOrDefault("bJumpCancelsEmote", true),
            UsesSecondaryFireInput = obj.GetOrDefault("bUsesSecondaryFireInput", false),
            IncludeAudioWithAnimDuration = obj.GetOrDefault("bIncludeAudioWithAnimDuration", false)
        };
    }

    private static VariantMontageMetaRecord AnalyzeMontageLoopAndMeta(UAnimMontage montage)
    {
        var rec = new VariantMontageMetaRecord
        {
            MontageLengthSeconds = montage.CalculateSequenceLength(),
            EnableAutoBlendOut = montage.GetOrDefault("bEnableAutoBlendOut", true)
        };

        if (montage.TryGetValue(out CUE4Parse.UE4.Assets.Objects.FStructFallback? blendIn, "BlendIn") && blendIn is not null)
            rec.BlendInTime = blendIn.GetOrDefault("BlendTime", 0.0f);
        if (montage.TryGetValue(out CUE4Parse.UE4.Assets.Objects.FStructFallback? blendOut, "BlendOut") && blendOut is not null)
            rec.BlendOutTime = blendOut.GetOrDefault("BlendTime", 0.0f);

        var sections = montage.CompositeSections ?? [];
        if (sections.Length == 0)
            return rec;

        // Sort sections by actual montage time (GetTime() accounts for LinkValue + LinkMethod)
        var ordered = sections.OrderBy(s => s.GetTime()).ToList();
        var sectionByName = new Dictionary<string, FCompositeSection>(StringComparer.OrdinalIgnoreCase);
        var durationByName = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            var name = s.SectionName.Text;
            var startTime = s.GetTime();
            sectionByName[name] = s;

            // End time is the next section with a strictly greater start time, or end of montage
            float endTime = rec.MontageLengthSeconds;
            for (var j = i + 1; j < ordered.Count; j++)
            {
                var nextStart = ordered[j].GetTime();
                if (nextStart > startTime + 0.0005f)
                {
                    endTime = nextStart;
                    break;
                }
            }

            float len = Math.Max(0f, endTime - startTime);
            durationByName[name] = len;

            var nextName = s.NextSectionName.IsNone ? null : s.NextSectionName.Text;
            rec.SectionGraph.Add(new MontageSectionGraphEntry
            {
                SectionName = name,
                NextSectionName = nextName,
                StartTime = startTime,
                Length = len,
                LoopsToSelf = nextName is not null && nextName.Equals(name, StringComparison.OrdinalIgnoreCase)
            });
        }

        // Walk section graph from sections[0] to accurately detect cycles (true looping!) vs termination (one-shot)
        var visitedOrder = new List<string>();
        var visitedIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var current = sections[0];
        var foundCycle = false;
        var cycleStartIdx = -1;

        while (current is not null)
        {
            var curName = current.SectionName.Text;
            if (visitedIndex.TryGetValue(curName, out var existingIdx))
            {
                foundCycle = true;
                cycleStartIdx = existingIdx;
                break;
            }

            visitedIndex[curName] = visitedOrder.Count;
            visitedOrder.Add(curName);

            if (current.NextSectionName.IsNone)
                break;

            var nextName = current.NextSectionName.Text;
            if (nextName.Equals(curName, StringComparison.OrdinalIgnoreCase))
            {
                foundCycle = true;
                cycleStartIdx = visitedOrder.Count - 1;
                break;
            }

            if (!sectionByName.TryGetValue(nextName, out var nextSec))
                break;

            current = nextSec;
        }

        // Check for outro/end sections not in the start-reachable path
        var hasOutro = sections.Any(s =>
            !visitedIndex.ContainsKey(s.SectionName.Text) &&
            (s.SectionName.Text.Contains("outro", StringComparison.OrdinalIgnoreCase)
             || s.SectionName.Text.Contains("end", StringComparison.OrdinalIgnoreCase)
             || s.SectionName.Text.Contains("stop", StringComparison.OrdinalIgnoreCase)
             || s.SectionName.Text.Contains("exit", StringComparison.OrdinalIgnoreCase)));

        rec.Loops = foundCycle;
        rec.HasOutro = hasOutro;

        if (foundCycle)
        {
            float loopStartTime = sectionByName.TryGetValue(visitedOrder[cycleStartIdx], out var loopSec)
                ? loopSec.GetTime()
                : 0f;

            float introDur = 0f;
            for (var i = 0; i < cycleStartIdx; i++)
            {
                // Skip alias sections starting at the exact same timestamp as the loop section
                if (sectionByName.TryGetValue(visitedOrder[i], out var secI)
                    && Math.Abs(secI.GetTime() - loopStartTime) <= 0.01f)
                    continue;
                introDur += durationByName.GetValueOrDefault(visitedOrder[i], 0f);
            }

            float loopDur = 0f;
            for (var i = cycleStartIdx; i < visitedOrder.Count; i++)
                loopDur += durationByName.GetValueOrDefault(visitedOrder[i], 0f);

            rec.HasIntro = introDur > 0.01f;
            rec.IntroDurationSeconds = introDur;
            rec.LoopDurationSeconds = loopDur > 0.01f ? loopDur : rec.MontageLengthSeconds;
            rec.LoopType = rec.HasIntro ? "intro_then_loop" : "continuous_loop";
        }
        else
        {
            rec.HasIntro = false;
            rec.IntroDurationSeconds = 0f;
            rec.LoopDurationSeconds = 0f;
            rec.LoopType = "one_shot";
        }

        return rec;
    }

    private static List<FAnimNotifyEvent> CollectAllNotifies(UAnimMontage montage)
    {
        var notifies = new List<FAnimNotifyEvent>();
        notifies.AddRange(montage.GetOrDefault("Notifies", Array.Empty<FAnimNotifyEvent>()));

        var seenSeq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (montage.CompositeSections is { Length: > 0 })
        {
            foreach (var sec in montage.CompositeSections)
            {
                var seq = sec.LinkedSequence.Load<UAnimSequence>();
                if (seq is not null && seenSeq.Add(seq.GetPathName()) && seq.Notifies is { Length: > 0 })
                    notifies.AddRange(seq.Notifies);
            }
        }
        if (montage.SlotAnimTracks is { Length: > 0 })
        {
            foreach (var slot in montage.SlotAnimTracks)
            {
                foreach (var seg in slot.AnimTrack.AnimSegments)
                {
                    var seq = seg.AnimReference.Load<UAnimSequence>();
                    if (seq is not null && seenSeq.Add(seq.GetPathName()) && seq.Notifies is { Length: > 0 })
                        notifies.AddRange(seq.Notifies);
                }
            }
        }
        return notifies;
    }

    private sealed class SimplePropSection
    {
        public string SectionName { get; init; } = "";
        public string? NextSectionName { get; init; }
        public UAnimSequence Sequence { get; init; } = null!;
        public float StartTime { get; init; }
        public bool Loops { get; init; }
    }

    private static List<SimplePropSection> CollectSimpleMontageSections(UAnimMontage montage)
    {
        var list = new List<SimplePropSection>();
        var seenSeqs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (montage.CompositeSections is { Length: > 0 })
        {
            foreach (var sec in montage.CompositeSections)
            {
                var seq = sec.LinkedSequence.Load<UAnimSequence>();
                if (seq is null) continue;
                var nextName = sec.NextSectionName.IsNone ? null : sec.NextSectionName.Text;
                var loops = nextName is not null && nextName.Equals(sec.SectionName.Text, StringComparison.OrdinalIgnoreCase);
                list.Add(new SimplePropSection
                {
                    SectionName = sec.SectionName.Text,
                    NextSectionName = nextName,
                    Sequence = seq,
                    StartTime = sec.GetTime(),
                    Loops = loops
                });
                seenSeqs.Add(seq.GetPathName());
            }
        }

        if (montage.SlotAnimTracks is { Length: > 0 })
        {
            foreach (var slot in montage.SlotAnimTracks)
            {
                foreach (var seg in slot.AnimTrack.AnimSegments)
                {
                    var seq = seg.AnimReference.Load<UAnimSequence>();
                    if (seq is null || !seenSeqs.Add(seq.GetPathName())) continue;
                    list.Add(new SimplePropSection
                    {
                        SectionName = $"Slot:{slot.SlotName.Text}",
                        NextSectionName = null,
                        Sequence = seq,
                        StartTime = seg.StartPos,
                        Loops = seg.LoopingCount != 1
                    });
                }
            }
        }

        return list;
    }

    private static (string RelPath, long WrittenBytes) ExportStaticMeshGlb(
        UStaticMesh mesh,
        string outDir,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedGlbs,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = Program.SanitizeRelPath(mesh.GetCleanedExportPath());
        var relPath = $"props/{cleanPath}.glb";
        if (exportedGlbs.TryGetValue(relPath, out var existing))
            return (existing, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedGlbs.TryGetValue(relPath, out existing))
                return (existing, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedGlbs[relPath] = relPath;
                return (relPath, 0);
            }

            if (resume && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            {
                exportedGlbs[relPath] = relPath;
                return (relPath, 0);
            }

            using var dto = new StaticMeshDto(mesh, options);
            if (dto.LODs.Count == 0)
                throw new Exception("StaticMesh has 0 LODs");

            var files = new GltfMeshFormat().BuildStaticMesh(mesh.Name, mesh.GetPathName(), options, dto);
            if (files.Count == 0)
                throw new Exception("GltfMeshFormat produced 0 files");

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, files[0].Data);
                writtenBytes = files[0].Data.Length;
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedGlbs[relPath] = relPath;
            return (relPath, writtenBytes);
        }
    }

    private static (string RelPath, long WrittenBytes) ExportSkeletalMeshGlb(
        USkeletalMesh mesh,
        string outDir,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedGlbs,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = Program.SanitizeRelPath(mesh.GetCleanedExportPath());
        var relPath = $"props/{cleanPath}.glb";
        if (exportedGlbs.TryGetValue(relPath, out var existing))
            return (existing, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedGlbs.TryGetValue(relPath, out existing))
                return (existing, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedGlbs[relPath] = relPath;
                return (relPath, 0);
            }

            if (resume && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            {
                exportedGlbs[relPath] = relPath;
                return (relPath, 0);
            }

            if (options.ExportMorphTargets)
                mesh.PopulateMorphTargetVerticesData();

            using var dto = new SkeletalMeshDto(mesh, options);
            if (dto.LODs.Count == 0)
                throw new Exception("SkeletalMesh has 0 LODs");

            var files = new GltfMeshFormat().BuildSkeletalMesh(mesh.Name, mesh.GetPathName(), options, dto);
            if (files.Count == 0)
                throw new Exception("GltfMeshFormat produced 0 files");

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, files[0].Data);
                writtenBytes = files[0].Data.Length;
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedGlbs[relPath] = relPath;
            return (relPath, writtenBytes);
        }
    }

    private static (string RelPath, long WrittenBytes) ExportSkeletalMeshPsk(
        USkeletalMesh mesh,
        string outDir,
        ActorXMeshFormat actorXMesh,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedPsks,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = Program.SanitizeRelPath(mesh.GetCleanedExportPath());
        var relPath = $"props/{cleanPath}.psk";
        if (exportedPsks.TryGetValue(relPath, out var existing))
            return (existing, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedPsks.TryGetValue(relPath, out existing))
                return (existing, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedPsks[relPath] = relPath;
                return (relPath, 0);
            }

            if (resume && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            {
                exportedPsks[relPath] = relPath;
                return (relPath, 0);
            }

            using var dto = new SkeletalMeshDto(mesh, options);
            if (dto.LODs.Count == 0)
                throw new Exception("SkeletalMesh has 0 LODs");

            var files = actorXMesh.BuildSkeletalMesh(mesh.Name, mesh.GetPathName(), options, dto);
            if (files.Count == 0)
                throw new Exception("ActorXMeshFormat produced 0 files");

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, files[0].Data);
                writtenBytes = files[0].Data.Length;
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedPsks[relPath] = relPath;
            return (relPath, writtenBytes);
        }
    }

    private static (string RelPath, long WrittenBytes) ExportPropAnimPsa(
        UAnimSequence sequence,
        string outDir,
        ActorXAnimFormat animFormat,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedPropAnims,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = Program.SanitizeRelPath(sequence.GetCleanedExportPath());
        var relPath = $"props/{cleanPath}.psa";
        if (exportedPropAnims.TryGetValue(relPath, out var existing))
            return (existing, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedPropAnims.TryGetValue(relPath, out existing))
                return (existing, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedPropAnims[relPath] = relPath;
                return (relPath, 0);
            }

            if (resume && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            {
                exportedPropAnims[relPath] = relPath;
                return (relPath, 0);
            }

            CAnimSet animSet = sequence.ConvertAnims();
            var files = animFormat.Build(sequence.Name, sequence.GetPathName(), options, animSet);
            if (files.Count == 0)
                throw new Exception("ActorXAnimFormat produced 0 files for prop anim");

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllBytes(fullPath, files[0].Data);
                writtenBytes = files[0].Data.Length;
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedPropAnims[relPath] = relPath;
            return (relPath, writtenBytes);
        }
    }
}
