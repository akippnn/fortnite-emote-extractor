using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.AssetRegistry.Objects;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.GameplayTags;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse.Utils;
using CUE4Parse_Conversion.Animations;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Formats.Animations;
using CUE4Parse_Conversion.Formats.Meshes;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Writers.ActorX.Structs.Animations;
using EpicManifestParser;
using EpicManifestParser.UE;
using FortnitePorting.CUE4Parse.Extensions;
using FortnitePorting.CUE4Parse.Models.Fortnite.Enums;
using FortnitePorting.CUE4Parse.Models.Fortnite.GameFeature;
using Newtonsoft.Json;
using UE4Config.Parsing;
using FGuid = CUE4Parse.UE4.Objects.Core.Misc.FGuid;

namespace EmoteExtractor;

internal sealed class CloneableManifestArchive : FArchive
{
    private readonly FFileManifest _manifestFile;
    private readonly Stream _stream;
    private readonly object _lock = new();

    public CloneableManifestArchive(FFileManifest manifestFile, VersionContainer? versions = null) : base(versions)
    {
        _manifestFile = manifestFile;
        _stream = manifestFile.GetStream();
        Name = manifestFile.FileName;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_lock)
            return _stream.Read(buffer, offset, count);
    }

    public override int ReadAt(long position, byte[] buffer, int offset, int count)
    {
        lock (_lock)
        {
            _stream.Position = position;
            var total = 0;
            while (total < count)
            {
                var read = _stream.Read(buffer, offset + total, count - total);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_lock)
            return _stream.Seek(offset, origin);
    }

    public override bool CanSeek => _stream.CanSeek;
    public override long Length => _stream.Length;
    public override long Position
    {
        get { lock (_lock) return _stream.Position; }
        set { lock (_lock) _stream.Position = value; }
    }

    public override string Name { get; }

    public override object Clone()
    {
        var cloned = new CloneableManifestArchive(_manifestFile, Versions);
        cloned.Position = Position;
        return cloned;
    }

    public override void Close() => _stream.Close();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _stream.Dispose();
    }
}

internal sealed class OnDemandFileProvider : AbstractVfsFileProvider
{
    public bool LoadOnDemandTocs { get; set; } = true;
    private readonly string _cacheDir;

    public OnDemandFileProvider(string cacheDir, VersionContainer version)
        : base(version, StringComparer.OrdinalIgnoreCase)
    {
        _cacheDir = cacheDir;
        SkipReferencedTextures = true;
    }

    public override void Initialize() { }

    public async Task RegisterManifestFilesAsync(FBuildPatchAppManifest manifest)
    {
        var tocCacheDir = Path.Combine(_cacheDir, "uondemandtoc", manifest.Meta.BuildVersion);
        Directory.CreateDirectory(tocCacheDir);

        var fileMap = new Dictionary<string, FFileManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in manifest.Files)
            fileMap[f.FileName] = f;

        var registered = 0;
        foreach (var file in manifest.Files)
        {
            if (!file.FileName.Contains("FortniteGame/Content/Paks", StringComparison.OrdinalIgnoreCase))
                continue;

            var ext = file.FileName.SubstringAfterLast('.').ToLowerInvariant();
            if (ext is "pak" or "utoc")
            {
                RegisterVfs(file.FileName, new Stream[] { file.GetStream() },
                    name => new CloneableManifestArchive(fileMap[name], Versions));
                registered++;
            }
            else if (ext is "uondemandtoc" && LoadOnDemandTocs)
            {
                var targetPath = Path.Combine(tocCacheDir, file.FileName.SubstringAfterLast('/'));
                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length == 0)
                {
                    await using var fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write);
                    await file.GetStream().CopyToAsync(fs);
                }

                var archive = new FByteArchive(targetPath, await File.ReadAllBytesAsync(targetPath), Versions);
                var ioChunkToc = new IoChunkToc(archive);
                await RegisterVfsAsync(ioChunkToc);
                registered++;
            }
        }

        Console.WriteLine($"[Init] Registered {registered} VFS archives from manifest {manifest.Meta.BuildVersion}");
    }
}

internal sealed class FortniteVersionResponse
{
    [JsonProperty("version")] public string Version { get; set; } = "";
    [JsonProperty("keys")] public FortniteVersionKeys? Keys { get; set; }
    [JsonProperty("mappings")] public FortniteVersionMappings? Mappings { get; set; }
}

internal sealed class FortniteVersionKeys
{
    [JsonProperty("mainKey")] public AesKeyEntry? MainKey { get; set; }
    [JsonProperty("extraKeys")] public List<AesKeyEntry> ExtraKeys { get; set; } = [];
}

internal sealed class AesKeyEntry
{
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("guid")] public string Guid { get; set; } = "";
}

internal sealed class FortniteVersionMappings
{
    [JsonProperty("url")] public string Url { get; set; } = "";
    [JsonProperty("md5Hash")] public string Md5Hash { get; set; } = "";
}

internal sealed class ManifestsResponse
{
    [JsonProperty("live")] public ManifestEntry? Live { get; set; }
    [JsonProperty("studio")] public ManifestEntry? Studio { get; set; }
}

internal sealed class ManifestEntry
{
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("version")] public string Version { get; set; } = "";
    [JsonProperty("url")] public string Url { get; set; } = "";
}

internal sealed class EpicAuthResponse
{
    [JsonProperty("access_token")] public string AccessToken { get; set; } = "";
}

internal sealed class Vec3Record
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
}

internal sealed class EmoteDanceMetadata
{
    public bool IsGroupEmote { get; set; }
    public bool IsGroupAnimationSync { get; set; }
    public float GroupSyncAnimOffset { get; set; }
    public string? GroupEmoteToStartLeader { get; set; }
    public string? GroupEmoteToStartFollower { get; set; }
    public string? GroupEmoteToStartLeaderIfBothOwn { get; set; }
    public string? GroupEmoteToStartFollowerIfBothOwn { get; set; }
    public string? GroupEmoteToStartLeaderAdHoc { get; set; }
    public string? GroupEmoteToStartFollowerAdHoc { get; set; }
    public Vec3Record? GroupEmotePositionOffset { get; set; }
    public float GroupEmotePositionOffsetTolerance { get; set; }
    public float GroupEmoteFollowDistance { get; set; }
    public bool LockGroupEmoteLeaderRotation { get; set; }
    public float GroupEmoteLeaderRotationYawOffset { get; set; }
    public float GroupEmoteFollowerRotationYawOffset { get; set; }
    public bool IsMovingEmote { get; set; }
    public float WalkForwardSpeed { get; set; }
    public bool MoveForwardOnly { get; set; }
    public bool MoveFollowingOnly { get; set; }
    public bool HasFacialAnimation { get; set; }
    public bool PlayRandomSection { get; set; }
    public string? CustomDanceAbility { get; set; }
}

internal sealed class EmoteRecord
{
    public string Id { get; set; } = "";
    public string AssetClass { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string ObjectPath { get; set; } = "";
    public bool IsHidden { get; set; }
    public List<string> Tags { get; set; } = [];
    public EmoteDanceMetadata? Metadata { get; set; }
    public List<EmoteVariantRecord> Variants { get; set; } = [];
}

internal sealed class EmoteVariantRecord
{
    public string Label { get; set; } = "";
    public string MontageName { get; set; } = "";
    public string MontagePath { get; set; } = "";
    public string? SkeletonName { get; set; }
    public string? SkeletonPath { get; set; }
    public List<EmoteSectionRecord> Sections { get; set; } = [];
}

internal sealed class EmoteSectionRecord
{
    public string SectionName { get; set; } = "";
    public string SequenceName { get; set; } = "";
    public string SequencePath { get; set; } = "";
    public string? PsaPath { get; set; }
    public float Time { get; set; }
    public float Length { get; set; }
    public float LinkValue { get; set; }
    public bool Loop { get; set; }
    public bool IsAdditive { get; set; }
    public string? BaseSequenceName { get; set; }
    public bool ReachableFromStart { get; set; }
    public string? SlotName { get; set; }
}

internal sealed class ExtractionError
{
    public string EmoteId { get; set; } = "";
    public string ObjectPath { get; set; } = "";
    public string Stage { get; set; } = "";
    public string Message { get; set; } = "";
}

public static class Program
{
    private const string FP_API_BASE = "https://api.fortniteporting.app/v2";
    private const string EPIC_OAUTH_URL = "https://account-public-service-prod03.ol.epicgames.com/account/api/oauth/token";
    private const string EPIC_BASIC_TOKEN = "basic ZWM2ODRiOGM2ODdmNDc5ZmFkZWEzY2IyYWQ4M2Y1YzY6ZTFmMzFjMjExZjI4NDEzMTg2MjYyZDM3YTEzZmM4NGQ=";

    private static readonly string[] HideNames = ["_CT", "_NPC", "_Sync", "_Follower", "_Owned", "Sprout"];
    private static readonly HashSet<string> TargetEmoteClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "AthenaDanceItemDefinition",
        "SparksJamEmoteItemDefinition",
        "AthenaAdHocSquadsJoinDanceItemDefinition",
        "PiggybackDanceItemDefinition",
        "FortEmoteItemDefinition"
    };

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Fortnite Emote Extractor (headless cross-platform CLI powered by CUE4Parse & FortnitePorting)

            Usage:
              EmoteExtractor [options]

            Options:
              --out <dir>            Output / local staging directory (default: ./out)
              --cache <dir>          Manifest & chunk cache directory (default: ./.cache)
              --ssh-target <spec>    Optional SSH target (e.g. "user@host" or "-i ~/.ssh/key user@host")
              --ssh-dest <dir>       Remote destination directory on SSH host
              --offset <N>           Start index into sorted emote registry (default: 0)
              --limit <N>            Max emotes to process (0 = all, default: 0)
              --batch-tag <tag>      Write index.<tag>.json / errors.<tag>.json for later merging
              --concurrency <N>      Parallel emote workers (default: 8)
              --flush-mb <MB>        Flush staged files to SSH host every N MB (default: 120)
              --filter <substr>      Only process emotes matching substring
              --sounds-only          Extract & decode emote audio tracks to Ogg Vorbis (.ogg)
              --props-and-meta       Extract 3D emote props (.glb/.psk/.psa) + loop/duration/rarity metadata
              --metadata-only        Extract only Unreal Engine emote/group metadata (metadata.json)
              --no-resume            Re-export files even if they already exist
              --wine-bin <path>      Path to Wine / CrossOver wine binary (for .rada/.binka on macOS/Linux)
              --wine-bottle <name>   CrossOver bottle name (optional)
              --radadec <path>       Path to radadec.exe (auto-detected in external/FortnitePorting)
              --binkadec <path>      Path to binkadec.exe (auto-detected in external/FortnitePorting)
              --vgmstream <path>     Path to vgmstream-cli (auto-detected)
              --ffmpeg <path>        Path to ffmpeg (auto-detected)
              --oggenc <path>        Path to oggenc (auto-detected)
              -h, --help             Show this help
            """);
    }

    public static async Task<int> Main(string[] args)
    {
        var outDir = Path.GetFullPath("./out");
        var cacheDir = Path.GetFullPath("./.cache");
        string? sshTarget = null;
        string? sshDest = null;
        var limit = 0;
        var offset = 0;
        var concurrency = 8;
        var resume = true;
        var soundsOnly = false;
        var propsAndMeta = false;
        var metadataOnly = false;
        var flushMb = 120L;
        string? filterId = null;
        string? batchTag = null;
        var audioTools = new AudioToolPaths();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    PrintUsage();
                    return 0;
                case "--inspect-usmap" when i + 1 < args.Length:
                {
                    var usmap = new FileUsmapTypeMappingsProvider(args[++i], StringComparer.Ordinal);
                    foreach (var cls in new[] { "AthenaDanceItemDefinition", "FortMontageItemDefinitionBase", "AthenaAdHocSquadsJoinDanceItemDefinition", "PiggybackDanceItemDefinition", "SparksJamEmoteItemDefinition", "FortEmoteItemDefinition" })
                    {
                        Console.WriteLine($"=== {cls} ===");
                        if (usmap.MappingsForGame?.Types.TryGetValue(cls, out var st) == true)
                        {
                            Console.WriteLine($"  Super: {st.SuperType}");
                            foreach (var (idx, prop) in st.Properties.OrderBy(k => k.Key))
                                Console.WriteLine($"  [{idx}] {prop.Name} : {prop.MappingType.Type} ({prop.MappingType.StructType ?? prop.MappingType.InnerType?.Type ?? prop.MappingType.EnumName ?? ""})");
                        }
                    }
                    return 0;
                }
                case "--out" when i + 1 < args.Length: outDir = Path.GetFullPath(args[++i]); break;
                case "--cache" when i + 1 < args.Length: cacheDir = Path.GetFullPath(args[++i]); break;
                case "--ssh-target" when i + 1 < args.Length: sshTarget = args[++i]; break;
                case "--ssh-dest" when i + 1 < args.Length: sshDest = args[++i]; break;
                case "--offset" when i + 1 < args.Length: offset = int.Parse(args[++i]); break;
                case "--limit" when i + 1 < args.Length: limit = int.Parse(args[++i]); break;
                case "--batch-tag" when i + 1 < args.Length: batchTag = args[++i]; break;
                case "--concurrency" when i + 1 < args.Length: concurrency = int.Parse(args[++i]); break;
                case "--flush-mb" when i + 1 < args.Length: flushMb = long.Parse(args[++i]); break;
                case "--filter" when i + 1 < args.Length: filterId = args[++i]; break;
                case "--sounds-only": soundsOnly = true; break;
                case "--props-and-meta": propsAndMeta = true; break;
                case "--metadata-only": metadataOnly = true; break;
                case "--no-resume": resume = false; break;
                case "--wine-bin" when i + 1 < args.Length: audioTools.WineBin = args[++i]; break;
                case "--wine-bottle" when i + 1 < args.Length: audioTools.WineBottle = args[++i]; break;
                case "--radadec" when i + 1 < args.Length: audioTools.RadadecExe = args[++i]; break;
                case "--binkadec" when i + 1 < args.Length: audioTools.BinkadecExe = args[++i]; break;
                case "--vgmstream" when i + 1 < args.Length: audioTools.VgmStreamBin = args[++i]; break;
                case "--ffmpeg" when i + 1 < args.Length: audioTools.FfmpegBin = args[++i]; break;
                case "--oggenc" when i + 1 < args.Length: audioTools.OggencBin = args[++i]; break;
            }
        }

        var useRemote = !string.IsNullOrWhiteSpace(sshTarget) && !string.IsNullOrWhiteSpace(sshDest);
        var swTotal = Stopwatch.StartNew();
        var modeLabel = metadataOnly ? "Metadata (UE group/traversal properties)"
            : propsAndMeta ? "Props & Loop/Extended Metadata (GLB/PSK/PSA)"
            : soundsOnly ? "Sounds (OGG)"
            : "Animations (PSA/PSK)";
        Console.WriteLine($"[Start] Mode: {modeLabel} | StageOut: {outDir} | Remote: {(useRemote ? $"{sshTarget}:{sshDest}" : "none")} | Cache: {cacheDir} | Offset: {offset} | Limit: {limit} | Concurrency: {concurrency} | Resume: {resume}");

        // 1. Verify native ACL support (required for animation and prop animation extraction)
        var nativesLoaded = CUE4ParseNatives.IsInitialized;
        var aclAvailable = CUE4ParseNatives.IsFeatureAvailable("ACL\0"u8);
        Console.WriteLine($"[Natives] CUE4ParseNatives loaded={nativesLoaded}, ACL={aclAvailable}");
        if (!soundsOnly && !metadataOnly && (!nativesLoaded || !aclAvailable))
        {
            Console.Error.WriteLine("[FATAL] CUE4Parse-Natives with ACL support is required to decompress Fortnite animations! Run scripts/setup.sh first.");
            return 1;
        }

        Directory.CreateDirectory(outDir);
        if (!soundsOnly && !metadataOnly && !propsAndMeta)
        {
            Directory.CreateDirectory(Path.Combine(outDir, "animations"));
            Directory.CreateDirectory(Path.Combine(outDir, "skeletons"));
        }
        Directory.CreateDirectory(cacheDir);

        // Pre-load already exported paths from remote NAS if resuming
        var remoteExistingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (useRemote && !soundsOnly && !metadataOnly && !propsAndMeta)
        {
            RunShell($"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"mkdir -p '{sshDest}/animations' '{sshDest}/skeletons'\"");
            if (resume)
            {
                var existingList = RunShellCapture($"ssh -o BatchMode=yes -o ConnectTimeout=15 {sshTarget} \"find '{sshDest}' -type f \\( -name '*.psa' -o -name '*.psk' \\) -size +0c -printf '%P\\n'\"");
                foreach (var line in existingList.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    remoteExistingFiles.Add(line);
                Console.WriteLine($"[Remote] Found {remoteExistingFiles.Count} existing .psa/.psk files on {sshTarget}:{sshDest}");
            }
        }

        using var apiClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        apiClient.DefaultRequestHeaders.UserAgent.ParseAdd("FortnitePorting/4.0.0-cli");

        // 2. Fetch latest Fortnite version info (keys + mappings) and manifests
        Console.WriteLine("[API] Fetching Fortnite version info and manifests...");
        var versionJson = await apiClient.GetStringAsync($"{FP_API_BASE}/fortnite/versions/latest");
        var versionInfo = JsonConvert.DeserializeObject<FortniteVersionResponse>(versionJson)
                          ?? throw new Exception("Failed to deserialize FortniteVersionResponse");

        var manifestsJson = await apiClient.GetStringAsync($"{FP_API_BASE}/fortnite/manifests");
        var manifests = JsonConvert.DeserializeObject<ManifestsResponse>(manifestsJson)
                        ?? throw new Exception("Failed to deserialize ManifestsResponse");

        if (manifests.Live?.Url is null)
            throw new Exception("Live manifest URL is null");

        Console.WriteLine($"[API] Fortnite version: {versionInfo.Version} | Live manifest: {manifests.Live.Version}");

        // 3. Get Epic Games client_credentials token for IoStoreOnDemand
        var epicToken = await GetEpicAuthTokenAsync(apiClient);
        Console.WriteLine($"[API] Epic OAuth token acquired: {!string.IsNullOrEmpty(epicToken)}");

        // 4. Register FortnitePorting UE object types
        ObjectTypeRegistry.RegisterEngine(typeof(UFortGameFeatureData).Assembly);

        // 5. Initialize On-Demand file provider
        var provider = new OnDemandFileProvider(cacheDir, new VersionContainer(EGame.GAME_UE6_0))
        {
            LoadOnDemandTocs = true,
            OnDemandOptions = new IoStoreOnDemandOptions
            {
                ChunkHostUri = new Uri("https://egdownload.fastly-edge.com/", UriKind.Absolute),
                ChunkCacheDirectory = new DirectoryInfo(cacheDir),
                Authorization = string.IsNullOrEmpty(epicToken) ? null : new AuthenticationHeaderValue("Bearer", epicToken),
                Timeout = TimeSpan.FromSeconds(120)
            }
        };

        var manifestHttpClient = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 256,
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
        })
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            Timeout = TimeSpan.FromSeconds(120)
        };

        var manifestOptions = new ManifestParseOptions
        {
            ChunkBaseUrl = "https://egdownload.fastly-edge.com/Builds/Fortnite/CloudDir/",
            ChunkCacheDirectory = cacheDir,
            ManifestCacheDirectory = cacheDir,
            Decompressor = Compression.Decompressor,
            CacheChunksAsIs = true,
            Client = manifestHttpClient
        };

        var manifestFileName = manifests.Live.Url.SubstringBefore('?').SubstringAfterLast('/');
        var manifestPath = Path.Combine(cacheDir, manifestFileName);
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length == 0)
        {
            Console.WriteLine($"[Manifest] Downloading {manifestFileName}...");
            var bytes = await apiClient.GetByteArrayAsync(manifests.Live.Url);
            await File.WriteAllBytesAsync(manifestPath, bytes);
        }
        else
        {
            Console.WriteLine($"[Manifest] Using cached {manifestFileName}");
        }

        Console.WriteLine("[Manifest] Deserializing Live manifest...");
        var liveManifest = FBuildPatchAppManifest.Deserialize(await File.ReadAllBytesAsync(manifestPath), manifestOptions);
        await provider.RegisterManifestFilesAsync(liveManifest);

        // 6. Initialize IoStoreOnDemand (Cloud/IoStoreOnDemand.ini) if present
        await InitializeOnDemandTocAsync(apiClient, liveManifest, provider, cacheDir);

        // 7. Submit AES keys
        if (versionInfo.Keys?.MainKey is not null)
        {
            Console.WriteLine($"[Keys] Submitting main key + {versionInfo.Keys.ExtraKeys.Count} extra keys...");
            await provider.SubmitKeyAsync(new FGuid(0u, 0u, 0u, 0u), new FAesKey(versionInfo.Keys.MainKey.Key));
            foreach (var extra in versionInfo.Keys.ExtraKeys)
            {
                await provider.SubmitKeyAsync(new FGuid(extra.Guid), new FAesKey(extra.Key));
            }
        }

        Console.WriteLine($"[VFS] Mounted {provider.MountedVfs.Count} VFS archives ({provider.Files.Count} files). Loading virtual paths...");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            provider.LoadVirtualPaths();
            provider.PostMount();
            var hasBr = provider.VirtualPaths.Keys.Any(k => k.Contains("BRCosmetics", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"[VFS] Virtual paths loaded (attempt {attempt}): {provider.VirtualPaths.Count} entries | BRCosmetics={hasBr}");
            if (hasBr) break;
            if (attempt == 3)
                throw new Exception("BRCosmetics virtual path failed to mount after 3 attempts!");
            await Task.Delay(2000);
        }

        // 8. Download & load .usmap mappings
        if (versionInfo.Mappings?.Url is { Length: > 0 } mappingsUrl)
        {
            var usmapName = mappingsUrl.SubstringBefore('?').SubstringAfterLast('/');
            var usmapPath = Path.Combine(cacheDir, usmapName);
            var needDownload = !File.Exists(usmapPath) || new FileInfo(usmapPath).Length == 0;
            if (!needDownload && !string.IsNullOrEmpty(versionInfo.Mappings.Md5Hash))
            {
                var localMd5 = ComputeMd5(usmapPath);
                if (!localMd5.Equals(versionInfo.Mappings.Md5Hash, StringComparison.OrdinalIgnoreCase))
                    needDownload = true;
            }
            if (needDownload)
            {
                Console.WriteLine($"[Mappings] Downloading {usmapName}...");
                var bytes = await apiClient.GetByteArrayAsync(mappingsUrl);
                await File.WriteAllBytesAsync(usmapPath, bytes);
            }
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(usmapPath, StringComparer.Ordinal);
            Console.WriteLine($"[Mappings] Loaded {usmapName}");
        }

        // 9. Load AssetRegistries
        Console.WriteLine("[Registry] Loading AssetRegistry*.bin files...");
        var assetRegistries = provider.Files
            .Where(x => x.Key.Contains("AssetRegistry", StringComparison.OrdinalIgnoreCase)
                        && x.Key.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                        && !x.Key.Contains("Editor", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var allAssets = new List<FPartialAssetData>();
        foreach (var (_, file) in assetRegistries)
        {
            var archive = await file.SafeCreateReaderAsync();
            if (archive is null) continue;
            try
            {
                var registry = new FPartialAssetRegistryState(archive);
                allAssets.AddRange(registry.PreallocatedAssetDataBuffers);
                Console.WriteLine($"[Registry] Loaded {file.Path} ({registry.PreallocatedAssetDataBuffers.Length} assets)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Registry][WARN] Failed {file.Path}: {ex.Message}");
            }
        }

        var emoteAssets = allAssets
            .Where(a => TargetEmoteClasses.Contains(a.AssetClass.Text))
            .Where(a => !a.AssetName.Text.EndsWith("Random", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.AssetName.Text, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (!string.IsNullOrEmpty(filterId))
        {
            emoteAssets = emoteAssets
                .Where(a => a.AssetName.Text.Contains(filterId, StringComparison.OrdinalIgnoreCase)
                         || a.PackageName.Text.Contains(filterId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        Console.WriteLine($"[Emotes] Total emote assets in registry: {emoteAssets.Count}");
        if (offset > 0 || limit > 0)
        {
            emoteAssets = emoteAssets.Skip(offset).Take(limit > 0 ? limit : emoteAssets.Count).ToList();
            Console.WriteLine($"[Emotes] Batch slice: offset={offset}, count={emoteAssets.Count}");
        }

        if (metadataOnly)
        {
            return await RunMetadataOnlyAsync(provider, emoteAssets, versionInfo.Version, manifests.Live.Version, outDir, batchTag, concurrency, swTotal);
        }

        if (propsAndMeta)
        {
            return await PropsAndMetaExtractor.RunAsync(
                provider,
                emoteAssets,
                versionInfo.Version,
                manifests.Live.Version,
                outDir,
                sshTarget,
                sshDest,
                batchTag,
                concurrency,
                flushMb,
                resume,
                swTotal);
        }

        if (soundsOnly)
        {
            audioTools.ResolveDefaults();
            return await SoundExtractor.RunAsync(
                provider,
                emoteAssets,
                versionInfo.Version,
                manifests.Live.Version,
                outDir,
                sshTarget,
                sshDest,
                batchTag,
                concurrency,
                flushMb,
                resume,
                audioTools,
                swTotal);
        }

        // 10. Export emotes in parallel with periodic NAS flushing
        var exportOptions = new ExportOptions(
            meshFormat: EMeshFormat.ActorX,
            naniteMeshFormat: ENaniteMeshFormat.NoNanite,
            meshQuality: EMeshQuality.All,
            textureFormat: ETextureFormat.Png,
            exportMorphTargets: true,
            exportMaterials: false);

        var animFormat = new ActorXAnimFormat();
        var meshFormat = new ActorXMeshFormat();

        var records = new ConcurrentBag<EmoteRecord>();
        var errors = new ConcurrentBag<ExtractionError>();
        var exportedSkeletons = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exportedAnims = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fileWriteLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var additiveSeqLocks = new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        var stageRwLock = new ReaderWriterLockSlim();

        long stagedBytes = 0;
        long totalUploadedBytes = 0;
        var flushInProgress = 0;
        var flushThresholdBytes = flushMb * 1024L * 1024L;

        var processedCount = 0;
        var totalAnimsExported = 0;
        var totalAnimsSkippedResume = 0;
        var totalEmotesWithVariants = 0;
        var totalEmotesWithoutMontage = 0;

        void FlushToNas(bool force)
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
                        var animFiles = Directory.EnumerateFiles(Path.Combine(outDir, "animations"), "*.psa", SearchOption.AllDirectories).ToList();
                        var skelFiles = Directory.EnumerateFiles(Path.Combine(outDir, "skeletons"), "*.psk", SearchOption.AllDirectories).ToList();
                        var fileCount = animFiles.Count + skelFiles.Count;
                        if (fileCount > 0)
                        {
                            var swFlush = Stopwatch.StartNew();
                            var cmd = $"COPYFILE_DISABLE=1 tar -cf - -C '{outDir}' animations skeletons | gzip -1 | ssh -o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=15 {sshTarget} \"tar -xzf - -C '{sshDest}'\"";
                            Exception? flushEx = null;
                            for (var attempt = 1; attempt <= 5; attempt++)
                            {
                                try
                                {
                                    RunShell(cmd);
                                    flushEx = null;
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    flushEx = ex;
                                    Console.WriteLine($"[NAS][WARN] Flush attempt {attempt}/5 failed: {ex.Message}");
                                    Thread.Sleep(3000 * attempt);
                                }
                            }
                            if (flushEx is not null) throw flushEx;

                            foreach (var f in animFiles) File.Delete(f);
                            foreach (var f in skelFiles) File.Delete(f);

                            Interlocked.Add(ref totalUploadedBytes, currentStaged);
                            Interlocked.Exchange(ref stagedBytes, 0);
                            Console.WriteLine($"[NAS] Flushed {fileCount} files ({currentStaged / (1024.0 * 1024.0):F1} MB raw) in {swFlush.Elapsed.TotalSeconds:F1}s (total uploaded: {Interlocked.Read(ref totalUploadedBytes) / (1024.0 * 1024.0 * 1024.0):F2} GB)");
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
                    catch (Exception loadEx)
                    {
                        lastLoadEx = loadEx;
                        if (attempt < 3) await Task.Delay(500 * attempt, ct);
                    }
                }
                if (lastLoadEx is not null)
                {
                    var errMsg = $"{lastLoadEx.GetType().Name}: {lastLoadEx.Message}";
                    if (lastLoadEx.InnerException is not null)
                        errMsg += $" -> {lastLoadEx.InnerException.GetType().Name}: {lastLoadEx.InnerException.Message}";
                    if (errors.Count < 3)
                        Console.WriteLine($"[ERR] {emoteId} ({objPath}): {lastLoadEx}");
                    else if (errors.Count < 15)
                        Console.WriteLine($"[ERR] {emoteId} ({objPath}): {errMsg}");
                    errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "LoadEmote", Message = errMsg });
                    return;
                }
                if (emoteObj is null)
                {
                    errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "LoadEmote", Message = "LoadPackageObject returned null" });
                    return;
                }

                var displayName = emoteObj.GetAnyOrDefault<FText?>("DisplayName", "ItemName")?.Text ?? emoteId;
                var description = emoteObj.GetAnyOrDefault<FText?>("Description", "ItemDescription")?.Text?.TrimEnd() ?? "";
                var tags = ExtractGameplayTags(emoteObj);
                var isHidden = HideNames.Any(h => assetData.PackageName.Text.Contains(h, StringComparison.OrdinalIgnoreCase))
                               || assetData.PackageName.Text.Contains("Placeholder", StringComparison.OrdinalIgnoreCase);

                var record = new EmoteRecord
                {
                    Id = emoteId,
                    AssetClass = assetData.AssetClass.Text,
                    DisplayName = displayName,
                    Description = description,
                    ObjectPath = objPath,
                    IsHidden = isHidden,
                    Tags = tags,
                    Metadata = ExtractDanceMetadata(emoteObj)
                };

                var montages = CollectAllMontages(emoteObj);
                if (montages.Count == 0)
                    Interlocked.Increment(ref totalEmotesWithoutMontage);
                else
                    Interlocked.Increment(ref totalEmotesWithVariants);

                foreach (var (label, montage) in montages)
                {
                    var variantRecord = new EmoteVariantRecord
                    {
                        Label = label,
                        MontageName = montage.Name,
                        MontagePath = montage.GetPathName()
                    };

                    try
                    {
                        if (montage.Skeleton?.Load<USkeleton>() is { } skeleton)
                        {
                            variantRecord.SkeletonName = skeleton.Name;
                            var (skelRel, skelBytes) = ExportSkeleton(
                                skeleton, outDir, meshFormat, exportOptions, resume,
                                remoteExistingFiles, exportedSkeletons, fileWriteLocks, stageRwLock);
                            variantRecord.SkeletonPath = skelRel;
                            if (skelBytes > 0) Interlocked.Add(ref stagedBytes, skelBytes);
                        }

                        var sections = CollectMontageSections(montage);
                        foreach (var sec in sections)
                        {
                            string? psaRelPath = null;
                            try
                            {
                                var (relPath, newlyWritten, writtenBytes) = ExportAnimSequence(
                                    sec.Sequence,
                                    sec.BaseSequence,
                                    outDir,
                                    animFormat,
                                    exportOptions,
                                    resume,
                                    remoteExistingFiles,
                                    exportedAnims,
                                    fileWriteLocks,
                                    additiveSeqLocks,
                                    stageRwLock);
                                psaRelPath = relPath;
                                if (newlyWritten)
                                {
                                    Interlocked.Increment(ref totalAnimsExported);
                                    Interlocked.Add(ref stagedBytes, writtenBytes);
                                }
                                else
                                {
                                    Interlocked.Increment(ref totalAnimsSkippedResume);
                                }
                            }
                            catch (Exception animEx)
                            {
                                errors.Add(new ExtractionError
                                {
                                    EmoteId = emoteId,
                                    ObjectPath = sec.Sequence.GetPathName(),
                                    Stage = $"ExportAnim({label}/{sec.SectionName})",
                                    Message = animEx.Message
                                });
                            }

                            variantRecord.Sections.Add(new EmoteSectionRecord
                            {
                                SectionName = sec.SectionName,
                                SequenceName = sec.Sequence.Name,
                                SequencePath = sec.Sequence.GetPathName(),
                                PsaPath = psaRelPath,
                                Time = sec.Time,
                                Length = sec.Length,
                                LinkValue = sec.LinkValue,
                                Loop = sec.Loop,
                                IsAdditive = sec.BaseSequence is not null,
                                BaseSequenceName = sec.BaseSequence?.Name,
                                ReachableFromStart = sec.ReachableFromStart,
                                SlotName = sec.SlotName
                            });
                        }
                    }
                    catch (Exception varEx)
                    {
                        errors.Add(new ExtractionError
                        {
                            EmoteId = emoteId,
                            ObjectPath = montage.GetPathName(),
                            Stage = $"ExportVariant({label})",
                            Message = varEx.Message
                        });
                    }

                    record.Variants.Add(variantRecord);
                }

                records.Add(record);
            }
            catch (Exception ex)
            {
                errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "ProcessEmote", Message = ex.Message });
            }
            finally
            {
                var done = Interlocked.Increment(ref processedCount);
                if (Interlocked.Read(ref stagedBytes) >= flushThresholdBytes)
                    FlushToNas(force: false);

                if (done % 50 == 0 || done == emoteAssets.Count)
                {
                    Console.WriteLine($"[Progress] {done}/{emoteAssets.Count} emotes | unique PSA: {exportedAnims.Count} | unique PSK: {exportedSkeletons.Count} | errors: {errors.Count} | elapsed: {swTotal.Elapsed:hh\\:mm\\:ss}");
                }
            }

            await ValueTask.CompletedTask;
        });

        FlushToNas(force: true);

        var sortedRecords = records.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList();
        var sortedErrors = errors.OrderBy(e => e.EmoteId, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Stage).ToList();

        var indexPayload = new
        {
            fortniteVersion = versionInfo.Version,
            manifestVersion = manifests.Live.Version,
            extractedAtUtc = DateTime.UtcNow.ToString("O"),
            format = "ActorX (psa + psk)",
            stats = new
            {
                totalEmotesScanned = emoteAssets.Count,
                emotesIndexed = sortedRecords.Count,
                emotesWithAnimations = totalEmotesWithVariants,
                emotesWithoutMontage = totalEmotesWithoutMontage,
                totalVariants = sortedRecords.Sum(r => r.Variants.Count),
                totalSectionReferences = sortedRecords.Sum(r => r.Variants.Sum(v => v.Sections.Count)),
                uniquePsaFiles = exportedAnims.Count,
                uniquePskFiles = exportedSkeletons.Count,
                newlyWrittenPsa = totalAnimsExported,
                reusedExistingPsa = totalAnimsSkippedResume,
                errorCount = sortedErrors.Count
            },
            emotes = sortedRecords
        };

        var suffixTag = string.IsNullOrWhiteSpace(batchTag) ? "" : $".{batchTag}";
        var indexFileName = $"index{suffixTag}.json";
        var errorsFileName = $"errors{suffixTag}.json";
        var indexPath = Path.Combine(outDir, indexFileName);
        await File.WriteAllTextAsync(indexPath, JsonConvert.SerializeObject(indexPayload, Formatting.Indented));

        var errorsPath = Path.Combine(outDir, errorsFileName);
        await File.WriteAllTextAsync(errorsPath, JsonConvert.SerializeObject(sortedErrors, Formatting.Indented));

        if (useRemote && string.IsNullOrWhiteSpace(batchTag))
        {
            Console.WriteLine($"[NAS] Uploading {indexFileName} and {errorsFileName} to {sshTarget}:{sshDest}...");
            RunShell($"COPYFILE_DISABLE=1 tar -cf - -C '{outDir}' '{indexFileName}' '{errorsFileName}' | gzip -1 | ssh -o BatchMode=yes {sshTarget} \"tar -xzf - -C '{sshDest}'\"");
        }

        Console.WriteLine();
        Console.WriteLine($"[Done] Elapsed: {swTotal.Elapsed}");
        Console.WriteLine($"  Emotes scanned:       {emoteAssets.Count}");
        Console.WriteLine($"  Emotes with anims:    {totalEmotesWithVariants}");
        Console.WriteLine($"  Emotes w/o montage:   {totalEmotesWithoutMontage}");
        Console.WriteLine($"  Total variants:       {sortedRecords.Sum(r => r.Variants.Count)}");
        Console.WriteLine($"  Unique .psa files:    {exportedAnims.Count}");
        Console.WriteLine($"  Unique .psk files:    {exportedSkeletons.Count}");
        Console.WriteLine($"  Errors:               {sortedErrors.Count}");
        Console.WriteLine($"  Output:               {(useRemote ? $"{sshTarget}:{sshDest}" : outDir)}");

        return 0;
    }

    private static async Task<int> RunMetadataOnlyAsync(
        OnDemandFileProvider provider,
        List<FPartialAssetData> emoteAssets,
        string fortniteVersion,
        string manifestVersion,
        string outDir,
        string? batchTag,
        int concurrency,
        Stopwatch swTotal)
    {
        var results = new ConcurrentBag<EmoteRecord>();
        var errors = new ConcurrentBag<ExtractionError>();
        var processed = 0;
        var groupCount = 0;
        var movingCount = 0;

        await Parallel.ForEachAsync(emoteAssets, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (assetData, ct) =>
        {
            var emoteId = assetData.AssetName.Text;
            var objPath = assetData.ObjectPath;
            try
            {
                UObject? emoteObj = null;
                Exception? lastEx = null;
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        emoteObj = provider.LoadPackageObject(objPath);
                        lastEx = null;
                        break;
                    }
                    catch (KeyNotFoundException knf)
                    {
                        lastEx = knf;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (attempt < 3) await Task.Delay(400 * attempt, ct);
                    }
                }

                if (lastEx is not null || emoteObj is null)
                {
                    errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "LoadMetadata", Message = lastEx?.Message ?? "Null object" });
                    return;
                }

                var meta = ExtractDanceMetadata(emoteObj);
                if (meta.IsGroupEmote || meta.IsGroupAnimationSync || meta.GroupEmoteToStartLeader is not null || meta.GroupEmoteToStartFollower is not null)
                    Interlocked.Increment(ref groupCount);
                if (meta.IsMovingEmote)
                    Interlocked.Increment(ref movingCount);

                results.Add(new EmoteRecord
                {
                    Id = emoteId,
                    AssetClass = assetData.AssetClass.Text,
                    DisplayName = emoteObj.GetAnyOrDefault<FText?>("DisplayName", "ItemName")?.Text ?? emoteId,
                    Description = emoteObj.GetAnyOrDefault<FText?>("Description", "ItemDescription")?.Text?.TrimEnd() ?? "",
                    ObjectPath = objPath,
                    IsHidden = HideNames.Any(h => assetData.PackageName.Text.Contains(h, StringComparison.OrdinalIgnoreCase))
                               || assetData.PackageName.Text.Contains("Placeholder", StringComparison.OrdinalIgnoreCase),
                    Tags = ExtractGameplayTags(emoteObj),
                    Metadata = meta
                });
            }
            catch (Exception ex)
            {
                errors.Add(new ExtractionError { EmoteId = emoteId, ObjectPath = objPath, Stage = "ExtractMetadata", Message = ex.Message });
            }
            finally
            {
                var done = Interlocked.Increment(ref processed);
                if (done % 200 == 0 || done == emoteAssets.Count)
                    Console.WriteLine($"[Metadata] {done}/{emoteAssets.Count} | groupEmotes: {groupCount} | movingEmotes: {movingCount} | errors: {errors.Count} | elapsed: {swTotal.Elapsed:mm\\:ss}");
            }

            await ValueTask.CompletedTask;
        });

        var suffix = string.IsNullOrWhiteSpace(batchTag) ? "" : $".{batchTag}";
        var outPath = Path.Combine(outDir, $"metadata{suffix}.json");
        var payload = new
        {
            fortniteVersion,
            manifestVersion,
            extractedAtUtc = DateTime.UtcNow.ToString("O"),
            stats = new
            {
                emotesScanned = emoteAssets.Count,
                emotesExtracted = results.Count,
                groupEmotesByProperty = groupCount,
                movingEmotesByProperty = movingCount,
                errorCount = errors.Count
            },
            emotes = results.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToList()
        };
        await File.WriteAllTextAsync(outPath, JsonConvert.SerializeObject(payload, Formatting.Indented));
        Console.WriteLine($"[Metadata][Done] Wrote {outPath} ({results.Count} emotes, {groupCount} group, {movingCount} moving, {errors.Count} errors) in {swTotal.Elapsed:mm\\:ss}");
        return 0;
    }

    private static string? GetLinkedAssetId(UObject obj, string propName)
    {
        var path = obj.GetObjectPath(propName);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var afterDot = path.Contains('.') ? path.SubstringAfterLast('.') : path.SubstringAfterLast('/');
        return string.IsNullOrWhiteSpace(afterDot) ? path : afterDot;
    }

    internal static EmoteDanceMetadata ExtractDanceMetadata(UObject obj)
    {
        Vec3Record? posOffset = null;
        if (obj.TryGetValue(out FVector vec, "GroupEmotePositionOffset")
            && (MathF.Abs(vec.X) > 1e-4f || MathF.Abs(vec.Y) > 1e-4f || MathF.Abs(vec.Z) > 1e-4f))
        {
            posOffset = new Vec3Record { X = vec.X, Y = vec.Y, Z = vec.Z };
        }

        return new EmoteDanceMetadata
        {
            IsGroupEmote = obj.GetOrDefault("bGroupEmote", false),
            IsGroupAnimationSync = obj.GetOrDefault("bGroupAnimationSync", false),
            GroupSyncAnimOffset = obj.GetOrDefault("GroupSyncAnimOffset", 0.0f),
            GroupEmoteToStartLeader = GetLinkedAssetId(obj, "GroupEmoteToStartLeader"),
            GroupEmoteToStartFollower = GetLinkedAssetId(obj, "GroupEmoteToStartFollower"),
            GroupEmoteToStartLeaderIfBothOwn = GetLinkedAssetId(obj, "GroupEmoteToStartLeaderIfBothOwn"),
            GroupEmoteToStartFollowerIfBothOwn = GetLinkedAssetId(obj, "GroupEmoteToStartFollowerIfBothOwn"),
            GroupEmoteToStartLeaderAdHoc = GetLinkedAssetId(obj, "GroupEmoteToStartLeader_AdHocSquadUp"),
            GroupEmoteToStartFollowerAdHoc = GetLinkedAssetId(obj, "GroupEmoteToStartFollower_AdHocSquadUp"),
            GroupEmotePositionOffset = posOffset,
            GroupEmotePositionOffsetTolerance = obj.GetOrDefault("GroupEmotePositionOffsetTolerance", 0.0f),
            GroupEmoteFollowDistance = obj.GetOrDefault("GroupEmoteFollowDistance", 0.0f),
            LockGroupEmoteLeaderRotation = obj.GetOrDefault("bLockGroupEmoteLeaderRotation", false),
            GroupEmoteLeaderRotationYawOffset = obj.GetOrDefault("GroupEmoteLeaderRotationYawOffset", 0.0f),
            GroupEmoteFollowerRotationYawOffset = obj.GetOrDefault("GroupEmoteFollowerRotationYawOffset", 0.0f),
            IsMovingEmote = obj.GetOrDefault("bMovingEmote", false),
            WalkForwardSpeed = obj.GetOrDefault("WalkForwardSpeed", 0.0f),
            MoveForwardOnly = obj.GetOrDefault("bMoveForwardOnly", false),
            MoveFollowingOnly = obj.GetOrDefault("bMoveFollowingOnly", false),
            HasFacialAnimation = obj.GetOrDefault("bMontageContainsFacialAnimation", false),
            PlayRandomSection = obj.GetOrDefault("bPlayRandomSection", false),
            CustomDanceAbility = obj.GetObjectPath("CustomDanceAbility")
        };
    }

    internal static void RunShell(string command)
    {
        var shell = OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/sh";
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        if (OperatingSystem.IsMacOS()) psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        using var proc = Process.Start(psi) ?? throw new Exception("Failed to start shell process");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new Exception($"Shell command failed (exit {proc.ExitCode}): {stderr}");
    }

    internal static string RunShellCapture(string command)
    {
        var shell = OperatingSystem.IsMacOS() ? "/bin/zsh" : "/bin/sh";
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        if (OperatingSystem.IsMacOS()) psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);
        using var proc = Process.Start(psi) ?? throw new Exception("Failed to start shell process");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new Exception($"Shell command failed (exit {proc.ExitCode}): {stderr}");
        return stdout;
    }

    private static List<string> ExtractGameplayTags(UObject emoteObj)
    {
        var result = new List<string>();
        var tags = emoteObj.GetOrDefault<FGameplayTagContainer?>("GameplayTags");
        tags ??= emoteObj.GetDataListItem<FGameplayTagContainer?>("Tags");
        if (tags?.GameplayTags is { Length: > 0 } arr)
        {
            foreach (var t in arr)
                result.Add(t.TagName.Text);
        }
        return result;
    }

    internal static List<(string Label, UAnimMontage Montage)> CollectAllMontages(UObject asset)
    {
        var list = new List<(string Label, UAnimMontage Montage)>();
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddMontage(string label, UAnimMontage? montage)
        {
            if (montage is null) return;
            var uniqueLabel = label;
            var suffix = 2;
            while (!seenLabels.Add(uniqueLabel))
                uniqueLabel = $"{label} #{suffix++}";
            list.Add((uniqueLabel, montage));
        }

        var maleBase = asset.GetOrDefault<UAnimMontage?>("Animation");
        var frontEnd = asset.GetOrDefault<UAnimMontage?>("FrontEndAnimation");
        var femaleBase = asset.GetOrDefault<UAnimMontage?>("AnimationFemaleOverride");
        var frontEndFemale = asset.GetOrDefault<UAnimMontage?>("FrontEndAnimationFemaleOverride");

        if (maleBase is not null)
            AddMontage("Male Medium", maleBase);

        if (frontEnd is not null && (maleBase is null || !frontEnd.GetPathName().Equals(maleBase.GetPathName(), StringComparison.OrdinalIgnoreCase)))
            AddMontage(maleBase is null ? "FrontEnd (Default)" : "FrontEnd", frontEnd);

        if (femaleBase is not null)
            AddMontage("Female Medium", femaleBase);

        if (frontEndFemale is not null && (femaleBase is null || !frontEndFemale.GetPathName().Equals(femaleBase.GetPathName(), StringComparison.OrdinalIgnoreCase)))
            AddMontage("FrontEnd Female", frontEndFemale);

        var overrides = asset.GetOrDefault<FStructFallback[]>("AnimationOverrides", []);
        foreach (var ov in overrides)
        {
            var m = ov.GetOrDefault<UAnimMontage?>("EmoteMontage");
            if (m is null) continue;
            var gender = ov.GetEnumOrDefault<EFortCustomGender>("Gender").ToString();
            var bodyType = ov.GetEnumOrDefault<EFortCustomBodyType>("BodyType").ToString();
            AddMontage($"{gender} {bodyType}", m);
        }

        var frontEndOverrides = asset.GetOrDefault<FStructFallback[]>("FrontEndAnimationOverrides", []);
        foreach (var ov in frontEndOverrides)
        {
            var m = ov.GetOrDefault<UAnimMontage?>("EmoteMontage");
            if (m is null) continue;
            var gender = ov.GetEnumOrDefault<EFortCustomGender>("Gender").ToString();
            var bodyType = ov.GetEnumOrDefault<EFortCustomBodyType>("BodyType").ToString();
            AddMontage($"FrontEnd {gender} {bodyType}", m);
        }

        var groups = asset.GetDataListItem<FStructFallback[]>("Groups") ?? [];
        var groupIdx = 0;
        foreach (var group in groups)
        {
            var entries = group.GetOrDefault<FInstancedStruct[]>("Entries", []);
            foreach (var entry in entries)
            {
                if (entry.NonConstStruct is null) continue;
                var prefix = groups.Length > 1 ? $"DataList[{groupIdx}] " : "DataList ";
                if (entry.NonConstStruct.TryGetValue(out UAnimMontage? dlMale, "MaleMontage") && dlMale is not null)
                    AddMontage($"{prefix}Male", dlMale);
                if (entry.NonConstStruct.TryGetValue(out UAnimMontage? dlFemale, "FemaleMontage") && dlFemale is not null)
                    AddMontage($"{prefix}Female", dlFemale);
                if (entry.NonConstStruct.TryGetValue(out UAnimMontage? dlDefault, "DefaultMontage") && dlDefault is not null)
                    AddMontage($"{prefix}Default", dlDefault);
            }
            groupIdx++;
        }

        return list;
    }

    private sealed class CollectedSection
    {
        public string SectionName { get; init; } = "";
        public UAnimSequence Sequence { get; init; } = null!;
        public UAnimSequence? BaseSequence { get; init; }
        public float Time { get; init; }
        public float Length { get; init; }
        public float LinkValue { get; init; }
        public bool Loop { get; init; }
        public bool ReachableFromStart { get; init; }
        public string? SlotName { get; init; }
    }

    private static List<CollectedSection> CollectMontageSections(UAnimMontage montage)
    {
        var results = new List<CollectedSection>();
        var visitedSectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSeqPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var additiveSlot = montage.SlotAnimTracks?
            .FirstOrDefault(slot => slot.SlotName.Text.Equals("AdditiveCorrective", StringComparison.OrdinalIgnoreCase));

        (UAnimSequence Seq, UAnimSequence? BaseSeq) ResolveAdditive(UAnimSequence baseSeq, float segBeginTime)
        {
            if (additiveSlot is not null)
            {
                var addSeg = additiveSlot.AnimTrack.AnimSegments
                    .FirstOrDefault(x => Math.Abs(x.StartPos - segBeginTime) < 0.01f);
                var addSeq = addSeg?.AnimReference.Load<UAnimSequence>();
                if (addSeq is not null)
                    return (addSeq, baseSeq);
            }
            return (baseSeq, null);
        }

        void WalkSectionTree(FCompositeSection currentSection, float time)
        {
            var secName = currentSection.SectionName.Text;
            if (!visitedSectionNames.Add(secName)) return;

            var baseSeq = currentSection.LinkedSequence.Load<UAnimSequence>();
            if (baseSeq is not null)
            {
                var (seq, refBase) = ResolveAdditive(baseSeq, currentSection.SegmentBeginTime);
                var isLoop = currentSection.SectionName == currentSection.NextSectionName || currentSection.NextSectionName.IsNone;

                results.Add(new CollectedSection
                {
                    SectionName = secName,
                    Sequence = seq,
                    BaseSequence = refBase,
                    Time = currentSection.SegmentBeginTime + time,
                    Length = seq.SequenceLength,
                    LinkValue = currentSection.LinkValue,
                    Loop = isLoop,
                    ReachableFromStart = true,
                    SlotName = refBase is not null ? "AdditiveCorrective" : "DefaultSlot"
                });
                seenSeqPaths.Add(seq.GetPathName());
                if (refBase is not null) seenSeqPaths.Add(refBase.GetPathName());

                if (isLoop) return;
            }

            var nextSection = montage.CompositeSections
                .FirstOrDefault(s => currentSection.NextSectionName == s.SectionName);
            if (nextSection is null) return;

            var isSeqNext = Math.Abs(nextSection.SegmentBeginTime - currentSection.SegmentBeginTime) < 0.01f;
            WalkSectionTree(nextSection, isSeqNext ? time + currentSection.SegmentLength : time);
        }

        if (montage.CompositeSections is { Length: > 0 })
        {
            WalkSectionTree(montage.CompositeSections[0], 0.0f);

            foreach (var sec in montage.CompositeSections)
            {
                var secName = sec.SectionName.Text;
                if (visitedSectionNames.Contains(secName)) continue;
                visitedSectionNames.Add(secName);

                var baseSeq = sec.LinkedSequence.Load<UAnimSequence>();
                if (baseSeq is null) continue;

                var (seq, refBase) = ResolveAdditive(baseSeq, sec.SegmentBeginTime);
                var isLoop = sec.SectionName == sec.NextSectionName || sec.NextSectionName.IsNone;

                results.Add(new CollectedSection
                {
                    SectionName = secName,
                    Sequence = seq,
                    BaseSequence = refBase,
                    Time = sec.SegmentBeginTime,
                    Length = seq.SequenceLength,
                    LinkValue = sec.LinkValue,
                    Loop = isLoop,
                    ReachableFromStart = false,
                    SlotName = refBase is not null ? "AdditiveCorrective" : "DefaultSlot"
                });
                seenSeqPaths.Add(seq.GetPathName());
                if (refBase is not null) seenSeqPaths.Add(refBase.GetPathName());
            }
        }

        if (montage.SlotAnimTracks is { Length: > 0 })
        {
            foreach (var slot in montage.SlotAnimTracks)
            {
                var slotName = slot.SlotName.Text;
                if (slotName.Equals("AdditiveCorrective", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var seg in slot.AnimTrack.AnimSegments)
                {
                    var seq = seg.AnimReference.Load<UAnimSequence>();
                    if (seq is null) continue;
                    if (!seenSeqPaths.Add(seq.GetPathName())) continue;

                    var (resolvedSeq, refBase) = ResolveAdditive(seq, seg.StartPos);
                    results.Add(new CollectedSection
                    {
                        SectionName = $"Slot:{slotName}@{seg.StartPos:F2}",
                        Sequence = resolvedSeq,
                        BaseSequence = refBase,
                        Time = seg.StartPos,
                        Length = resolvedSeq.SequenceLength,
                        LinkValue = seg.StartPos,
                        Loop = seg.LoopingCount != 1,
                        ReachableFromStart = false,
                        SlotName = slotName
                    });
                }
            }
        }

        return results;
    }

    private static (string RelPath, long WrittenBytes) ExportSkeleton(
        USkeleton skeleton,
        string outDir,
        ActorXMeshFormat meshFormat,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedSkeletons,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = SanitizeRelPath(skeleton.GetCleanedExportPath());
        var relPath = $"skeletons/{cleanPath}.psk";
        if (exportedSkeletons.TryGetValue(relPath, out var existing))
            return (existing, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedSkeletons.TryGetValue(relPath, out existing))
                return (existing, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedSkeletons[relPath] = relPath;
                return (relPath, 0);
            }

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                if (!resume || !File.Exists(fullPath) || new FileInfo(fullPath).Length == 0)
                {
                    using var dto = new SkeletonDto(skeleton, options);
                    var files = meshFormat.BuildSkeleton(skeleton.Name, skeleton.GetPathName(), options, dto);
                    if (files.Count > 0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                        File.WriteAllBytes(fullPath, files[0].Data);
                        writtenBytes = files[0].Data.Length;
                    }
                }
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedSkeletons[relPath] = relPath;
            return (relPath, writtenBytes);
        }
    }

    private static (string RelPath, bool NewlyWritten, long WrittenBytes) ExportAnimSequence(
        UAnimSequence sequence,
        UAnimSequence? baseSequence,
        string outDir,
        ActorXAnimFormat animFormat,
        ExportOptions options,
        bool resume,
        HashSet<string> remoteExistingFiles,
        ConcurrentDictionary<string, string> exportedAnims,
        ConcurrentDictionary<string, object> fileWriteLocks,
        ConcurrentDictionary<string, object> additiveSeqLocks,
        ReaderWriterLockSlim stageRwLock)
    {
        var cleanPath = SanitizeRelPath(sequence.GetCleanedExportPath());
        var suffix = baseSequence is not null ? $"__base_{SanitizeFileName(baseSequence.Name)}" : "";
        var relPath = $"animations/{cleanPath}{suffix}.psa";

        if (exportedAnims.TryGetValue(relPath, out var existing))
            return (existing, false, 0);

        var fullPath = Path.Combine(outDir, relPath);
        var gate = fileWriteLocks.GetOrAdd(fullPath, _ => new object());
        lock (gate)
        {
            if (exportedAnims.TryGetValue(relPath, out existing))
                return (existing, false, 0);

            if (resume && remoteExistingFiles.Contains(relPath))
            {
                exportedAnims[relPath] = relPath;
                return (relPath, false, 0);
            }

            CAnimSet animSet;
            if (baseSequence is not null)
            {
                var seqGate = additiveSeqLocks.GetOrAdd(sequence.GetPathName(), _ => new object());
                lock (seqGate)
                {
                    var prevRef = sequence.RefPoseSeq;
                    sequence.RefPoseSeq = new ResolvedLoadedObject(baseSequence);
                    try
                    {
                        animSet = sequence.ConvertAnims();
                    }
                    finally
                    {
                        sequence.RefPoseSeq = prevRef;
                    }
                }
            }
            else
            {
                animSet = sequence.ConvertAnims();
            }

            var files = animFormat.Build(sequence.Name, sequence.GetPathName(), options, animSet);
            if (files.Count == 0)
                throw new Exception("ActorXAnimFormat produced 0 files");

            long writtenBytes = 0;
            stageRwLock.EnterReadLock();
            try
            {
                if (!resume || !File.Exists(fullPath) || new FileInfo(fullPath).Length == 0)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    File.WriteAllBytes(fullPath, files[0].Data);
                    writtenBytes += files[0].Data.Length;
                    for (var i = 1; i < files.Count; i++)
                    {
                        var extraPath = Path.Combine(
                            Path.GetDirectoryName(fullPath)!,
                            $"{Path.GetFileNameWithoutExtension(fullPath)}{files[i].NameSuffix}.psa");
                        File.WriteAllBytes(extraPath, files[i].Data);
                        writtenBytes += files[i].Data.Length;
                    }
                }
            }
            finally
            {
                stageRwLock.ExitReadLock();
            }

            exportedAnims[relPath] = relPath;
            return (relPath, true, writtenBytes);
        }
    }

    internal static string SanitizeRelPath(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
            parts[i] = SanitizeFileName(parts[i]);
        return string.Join('/', parts);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(invalid.Contains(ch) || ch == ':' ? '_' : ch);
        return sb.ToString();
    }

    private static async Task<string?> GetEpicAuthTokenAsync(HttpClient client)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, EPIC_OAUTH_URL);
            req.Headers.TryAddWithoutValidation("Authorization", EPIC_BASIC_TOKEN);
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials"
            });
            using var resp = await client.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync();
            return JsonConvert.DeserializeObject<EpicAuthResponse>(json)?.AccessToken;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API][WARN] Epic OAuth failed: {ex.Message}");
            return null;
        }
    }

    private static async Task InitializeOnDemandTocAsync(
        HttpClient client,
        FBuildPatchAppManifest manifest,
        OnDemandFileProvider provider,
        string cacheDir)
    {
        try
        {
            var iniFile = manifest.Files.FirstOrDefault(x =>
                x.FileName.Equals("Cloud/IoStoreOnDemand.ini", StringComparison.OrdinalIgnoreCase)
                || x.FileName.EndsWith("/IoStoreOnDemand.ini", StringComparison.OrdinalIgnoreCase));
            if (iniFile is null)
            {
                Console.WriteLine("[OnDemand] IoStoreOnDemand.ini not found in manifest (using .uondemandtoc files)");
                return;
            }

            using var stream = iniFile.GetStream();
            using var reader = new StreamReader(stream);
            var iniText = await reader.ReadToEndAsync();

            var config = new ConfigIni();
            config.Read(new StringReader(iniText));
            var tocPath = config.Sections
                .FirstOrDefault(s => s.Name?.Equals("Endpoint", StringComparison.OrdinalIgnoreCase) ?? false)?
                .Tokens.OfType<InstructionToken>()
                .FirstOrDefault(t => t.Key.Equals("TocPath", StringComparison.OrdinalIgnoreCase))?
                .Value.Replace("\"", string.Empty);

            if (string.IsNullOrEmpty(tocPath)) return;

            var tocName = tocPath.SubstringAfterLast('/');
            var localToc = Path.Combine(cacheDir, tocName);
            if (!File.Exists(localToc) || new FileInfo(localToc).Length == 0)
            {
                Console.WriteLine($"[OnDemand] Downloading {tocPath}...");
                var bytes = await client.GetByteArrayAsync($"https://download.epicgames.com/{tocPath}");
                await File.WriteAllBytesAsync(localToc, bytes);
            }

            await provider.RegisterVfsAsync(new IoChunkToc(localToc, provider.Versions));
            await provider.MountAsync();
            Console.WriteLine($"[OnDemand] Mounted IoStoreOnDemand TOC {tocName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OnDemand][WARN] Failed to initialize IoStoreOnDemand: {ex.Message}");
        }
    }

    private static string ComputeMd5(string filePath)
    {
        using var md5 = MD5.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(md5.ComputeHash(fs)).ToLowerInvariant();
    }
}
