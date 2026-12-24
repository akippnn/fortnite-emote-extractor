using System.Collections.Concurrent;
using System.Diagnostics;
using CUE4Parse.GameTypes.FN.Assets.Exports.Sound;
using CUE4Parse.UE4.AssetRegistry.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.MetaSound;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.Sound.Node;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse_Conversion.Sounds;
using FortnitePorting.CUE4Parse.Extensions;
using FortnitePorting.CUE4Parse.Models.Fortnite.AnimNotifies;
using Newtonsoft.Json;

namespace EmoteExtractor;

internal sealed class AudioToolPaths
{
    public string? WineBin { get; set; }
    public string? WineBottle { get; set; }
    public string? RadadecExe { get; set; }
    public string? BinkadecExe { get; set; }
    public string? VgmStreamBin { get; set; }
    public string? FfmpegBin { get; set; }
    public string? OggencBin { get; set; }

    public void ResolveDefaults()
    {
        var repoRoot = FindRepoRoot();

        RadadecExe ??= FirstExisting(
            repoRoot is not null ? Path.Combine(repoRoot, "external/FortnitePorting/src/FortnitePorting/Assets/Dependencies/radadec.exe") : null);
        BinkadecExe ??= FirstExisting(
            repoRoot is not null ? Path.Combine(repoRoot, "external/FortnitePorting/src/FortnitePorting/Assets/Dependencies/binkadec.exe") : null);
        VgmStreamBin ??= FirstExisting(
            repoRoot is not null ? Path.Combine(repoRoot, "external/audio-tools/vgmstream/vgmstream-cli") : null,
            FindOnPath("vgmstream-cli"));
        FfmpegBin ??= FirstExisting(
            FindOnPath("ffmpeg"),
            "/opt/homebrew/bin/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/usr/bin/ffmpeg");
        OggencBin ??= FirstExisting(
            FindOnPath("oggenc"),
            "/opt/homebrew/bin/oggenc",
            "/usr/local/bin/oggenc",
            "/usr/bin/oggenc");

        if (!OperatingSystem.IsWindows())
        {
            WineBin ??= FirstExisting(
                FindOnPath("wine"),
                FindOnPath("wine64"),
                "/Applications/CrossOver.app/Contents/SharedSupport/CrossOver/bin/wine",
                "/Applications/CrossOver Preview.app/Contents/SharedSupport/CrossOver/bin/wine");

            if (WineBottle is null && WineBin is not null && WineBin.Contains("CrossOver", StringComparison.OrdinalIgnoreCase))
            {
                var bottlesDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Library/Application Support/CrossOver/Bottles");
                if (Directory.Exists(bottlesDir))
                {
                    var firstBottle = Directory.EnumerateDirectories(bottlesDir).FirstOrDefault();
                    if (firstBottle is not null)
                        WineBottle = Path.GetFileName(firstBottle);
                }
            }
        }

        Console.WriteLine($"[AudioTools] wine={WineBin ?? "(native/none)"} bottle={WineBottle ?? "(none)"} radadec={RadadecExe ?? "(missing)"} binkadec={BinkadecExe ?? "(missing)"} vgmstream={VgmStreamBin ?? "(missing)"} oggenc={OggencBin ?? "(missing)"} ffmpeg={FfmpegBin ?? "(missing)"}");
    }

    private static string? FindRepoRoot()
    {
        var candidates = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
        foreach (var start in candidates)
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "external/FortnitePorting")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static string? FirstExisting(params string?[] paths)
    {
        foreach (var p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                return p;
        }
        return null;
    }

    private static string? FindOnPath(string exe)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, exe);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

internal sealed class EmoteSoundRecord
{
    public string WaveName { get; set; } = "";
    public string WavePath { get; set; } = "";
    public string? OggPath { get; set; }
    public string? Codec { get; set; }
    public float Time { get; set; }
    public bool Loop { get; set; }
    public string? SourceName { get; set; }
}

internal sealed class EmoteSoundsManifestEntry
{
    public string Id { get; set; } = "";
    public Dictionary<string, List<EmoteSoundRecord>> VariantSounds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class ExtractedSoundRef
{
    public required USoundWave Wave { get; init; }
    public float Time { get; init; }
    public bool Loop { get; init; }
    public string? SourceName { get; init; }
}

internal static class SoundExtractor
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
        AudioToolPaths tools,
        Stopwatch swTotal)
    {
        var useRemote = !string.IsNullOrWhiteSpace(sshTarget) && !string.IsNullOrWhiteSpace(sshDest);
        Directory.CreateDirectory(Path.Combine(outDir, "sounds"));
        var tmpRoot = Path.Combine(outDir, "_tmp_audio");
        Directory.CreateDirectory(tmpRoot);

        var remoteExistingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (useRemote)
        {
            Program.RunShell($"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"mkdir -p '{sshDest}/sounds'\"");
            if (resume)
            {
                var existingList = Program.RunShellCapture(
                    $"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"find '{sshDest}/sounds' -type f -name '*.ogg' -size +0c -printf 'sounds/%P\\n'\"");
                foreach (var line in existingList.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    remoteExistingFiles.Add(line);
                Console.WriteLine($"[Remote][Sounds] Found {remoteExistingFiles.Count} existing .ogg files on remote");
            }
        }

        var wineGate = new SemaphoreSlim(4, 4);
        var stageRwLock = new ReaderWriterLockSlim();
        var exportedWaves = new ConcurrentDictionary<string, (string RelPath, string Codec)>(StringComparer.OrdinalIgnoreCase);
        var waveAsyncLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);
        var entries = new ConcurrentBag<EmoteSoundsManifestEntry>();
        var errors = new ConcurrentBag<ExtractionError>();
        var codecCounts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        long stagedBytes = 0;
        long totalUploadedBytes = 0;
        var flushInProgress = 0;
        var flushThresholdBytes = flushMb * 1024L * 1024L;
        var processedCount = 0;
        var emotesWithSounds = 0;
        var newlyWrittenOgg = 0;
        var reusedOgg = 0;

        void FlushSoundsToNas(bool force)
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
                        var oggFiles = Directory.EnumerateFiles(Path.Combine(outDir, "sounds"), "*.ogg", SearchOption.AllDirectories).ToList();
                        if (oggFiles.Count > 0)
                        {
                            var swFlush = Stopwatch.StartNew();
                            var cmd = $"COPYFILE_DISABLE=1 tar -cf - -C '{outDir}' sounds | ssh -o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 {sshTarget} \"tar -xf - -C '{sshDest}'\"";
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
                                    Console.WriteLine($"[NAS][Sounds][WARN] Flush attempt {attempt}/5 failed: {ex.Message}");
                                    Thread.Sleep(3000 * attempt);
                                }
                            }
                            if (flushEx is not null) throw flushEx;

                            foreach (var f in oggFiles) File.Delete(f);
                            Interlocked.Add(ref totalUploadedBytes, currentStaged);
                            Interlocked.Exchange(ref stagedBytes, 0);
                            Console.WriteLine($"[NAS][Sounds] Flushed {oggFiles.Count} .ogg files ({currentStaged / (1024.0 * 1024.0):F1} MB) in {swFlush.Elapsed.TotalSeconds:F1}s (total: {Interlocked.Read(ref totalUploadedBytes) / (1024.0 * 1024.0):F1} MB)");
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

                var montages = Program.CollectAllMontages(emoteObj);
                var entry = new EmoteSoundsManifestEntry { Id = emoteId };
                var foundAnySound = false;

                foreach (var (label, montage) in montages)
                {
                    var soundRefs = CollectMontageSounds(montage);
                    if (soundRefs.Count == 0) continue;

                    var variantList = new List<EmoteSoundRecord>();
                    var seenInVariant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var sref in soundRefs)
                    {
                        var wavePath = sref.Wave.GetPathName();
                        var dedupKey = $"{wavePath}|{sref.Time:F3}|{sref.Loop}|{sref.SourceName}";
                        if (!seenInVariant.Add(dedupKey)) continue;

                        string? oggRel = null;
                        string? codec = null;
                        try
                        {
                            var (rel, fmt, wrote, bytes) = await ExportSoundWaveAsync(
                                sref.Wave, outDir, tmpRoot, resume, remoteExistingFiles,
                                exportedWaves, waveAsyncLocks, stageRwLock, wineGate, tools, ct);
                            oggRel = rel;
                            codec = fmt;
                            codecCounts.AddOrUpdate(fmt, 1, (_, c) => c + 1);
                            if (wrote)
                            {
                                Interlocked.Increment(ref newlyWrittenOgg);
                                Interlocked.Add(ref stagedBytes, bytes);
                            }
                            else
                            {
                                Interlocked.Increment(ref reusedOgg);
                            }
                        }
                        catch (Exception sx)
                        {
                            if (errors.Count < 15)
                                Console.WriteLine($"[ERR][Sound] {emoteId} ({sref.Wave.Name}): {sx.Message}");
                            errors.Add(new ExtractionError
                            {
                                EmoteId = emoteId,
                                ObjectPath = wavePath,
                                Stage = $"ExportSound({label})",
                                Message = sx.Message
                            });
                        }

                        variantList.Add(new EmoteSoundRecord
                        {
                            WaveName = sref.Wave.Name,
                            WavePath = wavePath,
                            OggPath = oggRel,
                            Codec = codec,
                            Time = sref.Time,
                            Loop = sref.Loop,
                            SourceName = sref.SourceName
                        });
                        if (oggRel is not null) foundAnySound = true;
                    }

                    if (variantList.Count > 0)
                        entry.VariantSounds[label] = variantList;
                }

                if (foundAnySound) Interlocked.Increment(ref emotesWithSounds);
                entries.Add(entry);
            }
            catch (Exception ex)
            {
                errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "ProcessEmoteSounds", Message = ex.Message });
            }
            finally
            {
                var done = Interlocked.Increment(ref processedCount);
                if (Interlocked.Read(ref stagedBytes) >= flushThresholdBytes)
                    FlushSoundsToNas(force: false);

                if (done % 50 == 0 || done == emoteAssets.Count)
                {
                    var codecsStr = string.Join(", ", codecCounts.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"));
                    Console.WriteLine($"[Sounds] {done}/{emoteAssets.Count} emotes | unique OGG: {exportedWaves.Count} | withSound: {emotesWithSounds} | codecs: [{codecsStr}] | errors: {errors.Count} | elapsed: {swTotal.Elapsed:hh\\:mm\\:ss}");
                }
            }
        });

        FlushSoundsToNas(force: true);
        try { Directory.Delete(tmpRoot, true); } catch { }

        var sortedEntries = entries.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var sortedErrors = errors.OrderBy(e => e.EmoteId, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Stage).ToList();

        var suffixTag = string.IsNullOrWhiteSpace(batchTag) ? "" : $".{batchTag}";
        var idxFile = Path.Combine(outDir, $"sounds_index{suffixTag}.json");
        var errFile = Path.Combine(outDir, $"sounds_errors{suffixTag}.json");

        var payload = new
        {
            fortniteVersion,
            manifestVersion,
            extractedAtUtc = DateTime.UtcNow.ToString("O"),
            stats = new
            {
                emotesScanned = emoteAssets.Count,
                emotesWithSounds,
                uniqueOggFiles = exportedWaves.Count,
                newlyWrittenOgg,
                reusedOgg,
                codecs = codecCounts.ToDictionary(k => k.Key, v => v.Value),
                errorCount = sortedErrors.Count
            },
            emotes = sortedEntries
        };

        await File.WriteAllTextAsync(idxFile, JsonConvert.SerializeObject(payload, Formatting.Indented));
        await File.WriteAllTextAsync(errFile, JsonConvert.SerializeObject(sortedErrors, Formatting.Indented));

        Console.WriteLine();
        Console.WriteLine($"[Sounds][Done] Elapsed: {swTotal.Elapsed}");
        Console.WriteLine($"  Emotes scanned:    {emoteAssets.Count}");
        Console.WriteLine($"  Emotes w/ sounds:  {emotesWithSounds}");
        Console.WriteLine($"  Unique .ogg files: {exportedWaves.Count}");
        Console.WriteLine($"  Newly written:     {newlyWrittenOgg}");
        Console.WriteLine($"  Reused existing:   {reusedOgg}");
        Console.WriteLine($"  Errors:            {sortedErrors.Count}");
        return 0;
    }

    private static List<ExtractedSoundRef> CollectMontageSounds(UAnimMontage montage)
    {
        var results = new List<ExtractedSoundRef>();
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

        foreach (var notify in notifies)
        {
            var stateObj = notify.NotifyStateClass?.Load();
            if (stateObj is FortAnimNotifyState_EmoteSound soundNotify)
            {
                var baseTime = notify.TriggerTimeOffset + notify.LinkValue;
                var cue = soundNotify.EmoteSound1P ?? soundNotify.EmoteSound3P;
                if (cue is not null)
                    WalkSoundCue(cue, baseTime, results);

                var meta = soundNotify.MetaEmoteSound1P ?? soundNotify.MetaEmoteSound3P;
                if (meta is not null)
                    WalkMetaSound(meta, baseTime, results);
                continue;
            }

            var notifyObj = notify.Notify?.Load();
            if (notifyObj is not null && notifyObj.ExportType.Contains("Sound", StringComparison.OrdinalIgnoreCase))
            {
                var baseTime = notify.TriggerTimeOffset + notify.LinkValue;
                if (notifyObj.TryGetValue(out USoundCue? playCue, "Sound") && playCue is not null)
                    WalkSoundCue(playCue, baseTime, results);
                else if (notifyObj.TryGetValue(out UMetaSoundSource? playMeta, "Sound") && playMeta is not null)
                    WalkMetaSound(playMeta, baseTime, results);
                else if (notifyObj.TryGetValue(out USoundWave? playWave, "Sound") && playWave is not null)
                    results.Add(new ExtractedSoundRef { Wave = playWave, Time = baseTime, Loop = false, SourceName = notifyObj.ExportType });
            }
        }

        return results;
    }

    private static void WalkSoundCue(USoundCue cue, float offsetTime, List<ExtractedSoundRef> results)
    {
        if (cue.FirstNode is null) return;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        WalkSoundNode(cue.FirstNode.Load<USoundNode>(), offsetTime, results, visited);
    }

    private static void WalkSoundNode(USoundNode? node, float offsetTime, List<ExtractedSoundRef> results, HashSet<string> visited)
    {
        if (node is null) return;
        if (!visited.Add(node.GetPathName())) return;

        switch (node)
        {
            case USoundNodeWavePlayer player:
            {
                var wave = player.SoundWave?.Load<USoundWave>();
                if (wave is not null)
                {
                    results.Add(new ExtractedSoundRef
                    {
                        Wave = wave,
                        Time = offsetTime,
                        Loop = player.GetOrDefault("bLooping", false),
                        SourceName = "SoundCue"
                    });
                }
                break;
            }
            case USoundNodeDelay delay:
            {
                var extra = delay.GetOrDefault("DelayMin", delay.GetOrDefault<float>("DelayMax"));
                foreach (var child in delay.ChildNodes ?? [])
                    WalkSoundNode(child.Load<USoundNode>(), offsetTime + extra, results, visited);
                break;
            }
            case UFortSoundNodeLicensedContentSwitcher switcher:
            {
                var children = switcher.ChildNodes ?? [];
                if (children.Length > 0)
                {
                    var before = results.Count;
                    WalkSoundNode(children[^1].Load<USoundNode>(), offsetTime, results, visited);
                    if (results.Count == before && children.Length > 1)
                        WalkSoundNode(children[0].Load<USoundNode>(), offsetTime, results, visited);
                }
                break;
            }
            case USoundNodeDialoguePlayer dialoguePlayer:
            {
                var param = dialoguePlayer.GetOrDefault<FStructFallback?>("DialogueWaveParameter");
                var dlgWave = param?.GetOrDefault<UDialogueWave?>("DialogueWave");
                var mappings = dlgWave?.GetOrDefault<FStructFallback[]>("ContextMappings") ?? [];
                foreach (var m in mappings)
                {
                    var wave = m.GetOrDefault<FPackageIndex?>("SoundWave")?.Load<USoundWave>();
                    if (wave is not null)
                        results.Add(new ExtractedSoundRef { Wave = wave, Time = offsetTime, Loop = false, SourceName = "DialogueWave" });
                }
                break;
            }
            default:
            {
                foreach (var child in node.ChildNodes ?? [])
                    WalkSoundNode(child.Load<USoundNode>(), offsetTime, results, visited);
                break;
            }
        }
    }

    private static void WalkMetaSound(UMetaSoundSource meta, float offsetTime, List<ExtractedSoundRef> results)
    {
        var doc = meta.GetOrDefault<FStructFallback?>("RootMetaSoundDocument")
                  ?? meta.GetOrDefault<FStructFallback?>("RootMetasoundDocument");
        if (doc is null) return;

        if (!doc.TryGetValue(out FStructFallback? rootGraph, "RootGraph") || rootGraph is null) return;
        if (!rootGraph.TryGetValue(out FStructFallback? interFace, "Interface") || interFace is null) return;
        if (!interFace.TryGetValue(out FStructFallback[]? inputs, "Inputs") || inputs is null) return;

        foreach (var input in inputs)
        {
            if (!input.TryGetValue(out FName typeName, "TypeName")) continue;
            if (!typeName.Text.Contains("WaveAsset", StringComparison.OrdinalIgnoreCase)) continue;

            var inputName = input.TryGetValue(out FName n, "Name") ? n.Text : "MetaSound";
            var isLoop = inputName.Contains("Loop", StringComparison.OrdinalIgnoreCase);

            var literal = input.GetOrDefault<FStructFallback?>("DefaultLiteral");
            if (literal is null && input.TryGetValue(out FStructFallback[]? defaults, "Defaults") && defaults is { Length: > 0 })
                literal = defaults[0].GetOrDefault<FStructFallback?>("Literal");

            if (literal is null) continue;
            if (!literal.TryGetValue(out FPackageIndex[]? objs, "AsUObject") || objs is null) continue;

            foreach (var objIdx in objs)
            {
                var wave = objIdx?.Load<USoundWave>();
                if (wave is null) continue;
                results.Add(new ExtractedSoundRef
                {
                    Wave = wave,
                    Time = offsetTime,
                    Loop = isLoop,
                    SourceName = $"MetaSound:{inputName}"
                });
            }
        }
    }

    private static async Task<(string RelPath, string Codec, bool NewlyWritten, long WrittenBytes)> ExportSoundWaveAsync(
        USoundWave soundWave,
        string outDir,
        string tmpRoot,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, (string RelPath, string Codec)> exportedWaves,
        ConcurrentDictionary<string, SemaphoreSlim> waveAsyncLocks,
        ReaderWriterLockSlim stageRwLock,
        SemaphoreSlim wineGate,
        AudioToolPaths tools,
        CancellationToken ct)
    {
        var cleanPath = Program.SanitizeRelPath(soundWave.GetCleanedExportPath());
        var relPath = $"sounds/{cleanPath}.ogg";

        if (exportedWaves.TryGetValue(relPath, out var existing))
            return (existing.RelPath, existing.Codec, false, 0);

        if (resume && remoteExistingFiles.Contains(relPath))
        {
            exportedWaves[relPath] = (relPath, "cached");
            return (relPath, "cached", false, 0);
        }

        var waveSem = waveAsyncLocks.GetOrAdd(relPath, _ => new SemaphoreSlim(1, 1));
        await waveSem.WaitAsync(ct);
        try
        {
            if (exportedWaves.TryGetValue(relPath, out existing))
                return (existing.RelPath, existing.Codec, false, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedWaves[relPath] = (relPath, "cached");
                return (relPath, "cached", false, 0);
            }

            var fullPath = Path.Combine(outDir, relPath);
            if (resume && File.Exists(fullPath) && new FileInfo(fullPath).Length > 0)
            {
                exportedWaves[relPath] = (relPath, "cached");
                return (relPath, "cached", false, 0);
            }

            soundWave.Decode(true, out var format, out var data);
            if (data is null || data.Length == 0)
                soundWave.Decode(false, out format, out data);
            if (data is null || data.Length == 0)
                throw new Exception($"SoundWave.Decode returned empty data (format={format})");

            format = (format ?? "unknown").ToLowerInvariant();
            var oggBytes = await ConvertAudioToOggAsync(data, format, tmpRoot, wineGate, tools, ct);

            long writtenBytes = 0;
            var newlyWritten = false;
            stageRwLock.EnterReadLock();
            try
            {
                if (!resume || !File.Exists(fullPath) || new FileInfo(fullPath).Length == 0)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    File.WriteAllBytes(fullPath, oggBytes);
                    writtenBytes = oggBytes.Length;
                    newlyWritten = true;
                }
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedWaves[relPath] = (relPath, format);
            return (relPath, format, newlyWritten, writtenBytes);
        }
        finally
        {
            waveSem.Release();
        }
    }

    private static async Task<byte[]> ConvertAudioToOggAsync(
        byte[] data,
        string format,
        string tmpRoot,
        SemaphoreSlim wineGate,
        AudioToolPaths tools,
        CancellationToken ct)
    {
        if (format == "ogg")
            return data;

        var id = Guid.NewGuid().ToString("N");
        var inPath = Path.Combine(tmpRoot, $"{id}.{format}");
        var wavPath = Path.Combine(tmpRoot, $"{id}.wav");
        var oggPath = Path.Combine(tmpRoot, $"{id}.ogg");

        try
        {
            await File.WriteAllBytesAsync(inPath, data, ct);

            if (format is "rada" or "binka")
            {
                var exe = format == "rada" ? tools.RadadecExe : tools.BinkadecExe;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
                    throw new Exception($"Missing decoder for {format}: pass --{(format == "rada" ? "radadec" : "binkadec")} or initialize external/FortnitePorting.");

                await wineGate.WaitAsync(ct);
                try
                {
                    ProcessStartInfo psi;
                    if (OperatingSystem.IsWindows())
                    {
                        psi = new ProcessStartInfo(exe)
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        };
                        psi.ArgumentList.Add("-i");
                        psi.ArgumentList.Add(inPath);
                        psi.ArgumentList.Add("-o");
                        psi.ArgumentList.Add(wavPath);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(tools.WineBin) || !File.Exists(tools.WineBin))
                            throw new Exception($"Decoding {format} on non-Windows requires Wine or CrossOver (pass --wine-bin).");

                        psi = new ProcessStartInfo(tools.WineBin)
                        {
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false
                        };
                        psi.Environment["WINEDEBUG"] = "-all";
                        if (!string.IsNullOrWhiteSpace(tools.WineBottle) && tools.WineBin.Contains("CrossOver", StringComparison.OrdinalIgnoreCase))
                        {
                            psi.ArgumentList.Add("--bottle");
                            psi.ArgumentList.Add(tools.WineBottle);
                        }
                        psi.ArgumentList.Add(exe);
                        psi.ArgumentList.Add("-i");
                        psi.ArgumentList.Add("Z:" + inPath.Replace('/', '\\'));
                        psi.ArgumentList.Add("-o");
                        psi.ArgumentList.Add("Z:" + wavPath.Replace('/', '\\'));
                    }

                    using var proc = Process.Start(psi) ?? throw new Exception("Failed to launch audio decoder");
                    var stderr = await proc.StandardError.ReadToEndAsync(ct);
                    await proc.WaitForExitAsync(ct);
                    if (proc.ExitCode != 0 || !File.Exists(wavPath) || new FileInfo(wavPath).Length == 0)
                        throw new Exception($"{Path.GetFileName(exe)} failed (exit {proc.ExitCode}): {stderr.Trim()}");
                }
                finally
                {
                    wineGate.Release();
                }
            }
            else if (format == "adpcm" && !string.IsNullOrWhiteSpace(tools.VgmStreamBin) && File.Exists(tools.VgmStreamBin))
            {
                var vg = new ProcessStartInfo(tools.VgmStreamBin)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                vg.ArgumentList.Add("-o");
                vg.ArgumentList.Add(wavPath);
                vg.ArgumentList.Add(inPath);
                using var proc = Process.Start(vg) ?? throw new Exception("Failed to launch vgmstream-cli");
                var stderr = await proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                if (proc.ExitCode != 0 || !File.Exists(wavPath) || new FileInfo(wavPath).Length == 0)
                    throw new Exception($"vgmstream-cli failed on adpcm (exit {proc.ExitCode}): {stderr.Trim()}");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(tools.FfmpegBin) || !File.Exists(tools.FfmpegBin))
                    throw new Exception($"ffmpeg not found to decode format '{format}'");

                var ff = new ProcessStartInfo(tools.FfmpegBin)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                ff.ArgumentList.Add("-y");
                ff.ArgumentList.Add("-v");
                ff.ArgumentList.Add("error");
                ff.ArgumentList.Add("-i");
                ff.ArgumentList.Add(inPath);
                ff.ArgumentList.Add(wavPath);
                using var proc = Process.Start(ff) ?? throw new Exception("Failed to launch ffmpeg");
                var stderr = await proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                if (proc.ExitCode != 0 || !File.Exists(wavPath) || new FileInfo(wavPath).Length == 0)
                    throw new Exception($"ffmpeg decode failed on {format} (exit {proc.ExitCode}): {stderr.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(tools.OggencBin) && File.Exists(tools.OggencBin))
            {
                var og = new ProcessStartInfo(tools.OggencBin)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                og.ArgumentList.Add("-Q");
                og.ArgumentList.Add("-q");
                og.ArgumentList.Add("6");
                og.ArgumentList.Add("-o");
                og.ArgumentList.Add(oggPath);
                og.ArgumentList.Add(wavPath);

                using var proc = Process.Start(og) ?? throw new Exception("Failed to launch oggenc");
                var stderr = await proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                if (proc.ExitCode != 0 || !File.Exists(oggPath) || new FileInfo(oggPath).Length == 0)
                    throw new Exception($"oggenc failed on {format} (exit {proc.ExitCode}): {stderr.Trim()}");
            }
            else if (!string.IsNullOrWhiteSpace(tools.FfmpegBin) && File.Exists(tools.FfmpegBin))
            {
                var ff = new ProcessStartInfo(tools.FfmpegBin)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                ff.ArgumentList.Add("-y");
                ff.ArgumentList.Add("-v");
                ff.ArgumentList.Add("error");
                ff.ArgumentList.Add("-i");
                ff.ArgumentList.Add(wavPath);
                ff.ArgumentList.Add("-c:a");
                ff.ArgumentList.Add("libvorbis");
                ff.ArgumentList.Add("-q:a");
                ff.ArgumentList.Add("6");
                ff.ArgumentList.Add(oggPath);

                using var proc = Process.Start(ff) ?? throw new Exception("Failed to launch ffmpeg");
                var stderr = await proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                if (proc.ExitCode != 0 || !File.Exists(oggPath) || new FileInfo(oggPath).Length == 0)
                    throw new Exception($"ffmpeg libvorbis encode failed on {format} (exit {proc.ExitCode}): {stderr.Trim()}");
            }
            else
            {
                throw new Exception("Neither oggenc (vorbis-tools) nor ffmpeg was found to encode .ogg audio.");
            }

            return await File.ReadAllBytesAsync(oggPath, ct);
        }
        finally
        {
            TryDelete(inPath);
            TryDelete(wavPath);
            TryDelete(oggPath);
        }
    }

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { }
    }
}
