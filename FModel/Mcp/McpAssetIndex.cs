#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using FModel.Settings;
using Newtonsoft.Json.Linq;
using Serilog;

namespace FModel.Mcp;

/// <summary>
/// In-memory class → package-path index backed by AssetRegistry or a lightweight metadata scan.
/// </summary>
public sealed class McpAssetIndex
{
    public const int CurrentSchemaVersion = 1;

    public enum BuildSource
    {
        None,
        AssetRegistry,
        MetadataScan
    }

    private readonly Dictionary<string, HashSet<string>> _byClass = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Distinct package paths counted once per class assignment.</summary>
    public BuildSource Source { get; private set; } = BuildSource.None;

    /// <summary>Total number of indexed package paths.</summary>
    public int EntryCount { get; private set; }

    public bool IsBuilt { get; private set; }

    public Task BuildBestEffortAsync(IFileProvider provider, CancellationToken cancellationToken)
    {
        return Task.Run(() => BuildBestEffort(provider, cancellationToken), cancellationToken);
    }

    private void BuildBestEffort(IFileProvider provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var registryBins = CollectRegistryBinFiles(provider);
        HashSet<string> registryPathsHandled = [];

        if (registryBins.Count > 0)
        {
            foreach (var file in registryBins)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryMergeRegistry(provider, file, registryPathsHandled);
            }

            if (registryPathsHandled.Count > 0)
            {
                Source = BuildSource.AssetRegistry;
                FinalizeRebuild();
                return;
            }

            Log.Warning("MCP asset index: {Count} AssetRegistry file(s) found but none yielded entries; falling back to metadata scan.",
                registryBins.Count);
        }

        BuildFromMetadataScan(provider, cancellationToken);
    }

    private static List<GameFile> CollectRegistryBinFiles(IFileProvider provider) =>
        provider.Files.Values
            .Where(f => string.Equals(f.Extension, "bin", StringComparison.OrdinalIgnoreCase) &&
                        f.Name.Contains("AssetRegistry", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void TryMergeRegistry(IFileProvider provider, GameFile file, HashSet<string> seenPaths)
    {
        try
        {
            if (!file.TryCreateReader(out var reader))
                return;

            using (reader)
            {
                reader.Versions = provider.Versions;

                var registry = new FAssetRegistryState(reader);
                var buffers = registry.PreallocatedAssetDataBuffers ?? Array.Empty<CUE4Parse.UE4.AssetRegistry.Objects.FAssetData>();
                foreach (var data in buffers)
                {
                    var className = data.AssetClass.Text;
                    if (string.IsNullOrEmpty(className))
                        continue;

                    var packageName = data.PackageName.Text;
                    var assetName = data.AssetName.Text;
                    if (string.IsNullOrEmpty(packageName) || string.IsNullOrEmpty(assetName))
                        continue;

                    objectPathCandidates(provider, packageName, assetName, out var canonical, out var withoutAsset);

                    if (!string.IsNullOrEmpty(canonical) && seenPaths.Add(canonical))
                        Add(className, canonical);
                    else if (!string.IsNullOrEmpty(withoutAsset) && seenPaths.Add(withoutAsset))
                        Add(className, withoutAsset);

                    foreach (var p in FallbackPaths(provider, packageName, assetName))
                    {
                        if (seenPaths.Add(p))
                            Add(className, p);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "MCP asset index: failed parsing registry {Path}", file.Path);
        }
    }

    private static IEnumerable<string> FallbackPaths(IFileProvider provider, string packageName, string assetName)
    {
        yield return $"{packageName}/{assetName}";

        if (packageName.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
        {
            var tail = packageName["/Game/".Length..];
            yield return $"{provider.ProjectName}/Content/{tail}/{assetName}";
        }
        else if (packageName.StartsWith("/Engine/", StringComparison.OrdinalIgnoreCase))
        {
            var tail = packageName["/Engine/".Length..];
            yield return $"Engine/{tail}/{assetName}";
        }

        yield return $"{packageName}.{assetName}";
    }

    private static void objectPathCandidates(IFileProvider provider, string packageName, string assetName,
        out string? canonicalFixed, out string? packageFixed)
    {
        canonicalFixed = null;
        packageFixed = null;

        try
        {
            var obj = $"{packageName}.{assetName}";
            canonicalFixed = provider.FixPath(obj);
        }
        catch
        {
            // ignored
        }

        try
        {
            packageFixed = provider.FixPath(packageName);
        }
        catch
        {
            // ignored
        }
    }

    private void BuildFromMetadataScan(IFileProvider provider, CancellationToken cancellationToken)
    {
        var fingerprint = BuildFingerprint(provider);
        var cachePath = ResolveCachePath(provider);

        cancellationToken.ThrowIfCancellationRequested();

        if (TryLoadFromDisk(provider, fingerprint, cachePath))
        {
            return;
        }

        _byClass.Clear();
        EntryCount = 0;
        Source = BuildSource.MetadataScan;

        var vfs = provider as IVfsFileProvider;
        var hasGlobal = vfs?.GlobalData is not null;

        var packages = provider.Files.Values
            .Where(f => f.IsUePackage)
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bag = new ConcurrentBag<(string ClassName, string Path)>();
        Parallel.ForEach(packages,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Environment.ProcessorCount <= 1 ? 1 : Environment.ProcessorCount / 2
            },
            file =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                TryClassifySinglePackage(provider, vfs, hasGlobal, file, bag);
            });

        cancellationToken.ThrowIfCancellationRequested();

        foreach (var (className, path) in bag)
            Add(className, path);

        TrySaveDisk(fingerprint, cachePath);
        FinalizeRebuild();
    }

    private static void TryClassifySinglePackage(IFileProvider provider, IVfsFileProvider? vfs, bool hasGlobalIoData, GameFile file,
        ConcurrentBag<(string ClassName, string Path)> bag)
    {
        string pathKey;
        try
        {
            pathKey = provider.FixPath(file.PathWithoutExtension);
        }
        catch
        {
            pathKey = file.PathWithoutExtension;
        }

        if (file is FIoStoreEntry && (!hasGlobalIoData || vfs?.GlobalData is null))
        {
            bag.Add(("UnknownClass", pathKey));
            return;
        }

        try
        {
            if (!provider.TryLoadPackage(file, out var package) || package is null)
            {
                bag.Add(("UnknownClass", pathKey));
                return;
            }

            switch (package)
            {
                case IoPackage io when io.ExportMapLength > 0:
                {
                    var clsName = io.ResolveObjectIndex(io.ExportMap[0].ClassIndex)?.Name.Text ?? "UnknownClass";
                    bag.Add((clsName, pathKey));
                    break;
                }
                case Package pk when pk.ExportMapLength > 0:
                {
                    var clsName = pk.ResolvePackageIndex(pk.ExportMap[0].ClassIndex)?.Name.Text ?? pk.ExportMap[0].ClassIndex.Name ?? "UnknownClass";
                    bag.Add((clsName, pathKey));
                    break;
                }
                default:
                    bag.Add(("UnknownClass", pathKey));
                    break;
            }
        }
        catch
        {
            bag.Add(("UnknownClass", pathKey));
        }
    }

    private bool TryLoadFromDisk(IFileProvider provider, string fingerprint, string cachePath)
    {
        Source = BuildSource.None;
        IsBuilt = false;
        EntryCount = 0;
        _byClass.Clear();

        try
        {
            if (!File.Exists(cachePath))
                return false;

            var json = File.ReadAllText(cachePath);
            var root = JObject.Parse(json);
            if (root.Value<int>("schema") != CurrentSchemaVersion)
                return false;
            if (!string.Equals(root.Value<string>("fingerprint"), fingerprint, StringComparison.Ordinal))
                return false;

            var byClass = root["by_class"] as JObject;
            if (byClass is null)
                return false;

            if (Enum.TryParse<BuildSource>(root.Value<string>("source"), true, out var parsed))
                Source = parsed;
            else
                Source = BuildSource.MetadataScan;

            _byClass.Clear();
            foreach (var prop in byClass.Properties())
            {
                var className = prop.Name;
                if (prop.Value is not JArray arr)
                    continue;

                foreach (var token in arr)
                {
                    if (token.Type == JTokenType.String)
                        Add(className, token.Value<string>()!);
                }
            }

            FinalizeRebuild();
            return IsBuilt && EntryCount > 0;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "MCP asset index: could not load cache {Path}", cachePath);
            Source = BuildSource.None;
            IsBuilt = false;
            EntryCount = 0;
            _byClass.Clear();
            return false;
        }
    }

    private void TrySaveDisk(string fingerprint, string cachePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var byClassJson = new JObject();
            foreach (var kvp in _byClass.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            {
                var arr = JArray.FromObject(kvp.Value.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray());
                byClassJson[kvp.Key] = arr;
            }

            var root = new JObject
            {
                ["schema"] = CurrentSchemaVersion,
                ["fingerprint"] = fingerprint,
                ["source"] = Source.ToString(),
                ["by_class"] = byClassJson
            };

            File.WriteAllText(cachePath, root.ToString());
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "MCP asset index: failed to write cache {Path}", cachePath);
        }
    }

    private static string BuildFingerprint(IFileProvider provider) => $"{provider.ProjectName}|{provider.Files.Count}";

    private static string ResolveCachePath(IFileProvider provider)
    {
        var safeName = Regex.Replace(provider.ProjectName, @"[^\w\-\.]+", "_");
        return Path.Combine(
            UserSettings.Default.OutputDirectory,
            ".mcp_cache",
            $"{safeName}_class_index.json");
    }

    private void Add(string className, string path)
    {
        if (!_byClass.TryGetValue(className, out var set))
        {
            set = [];
            _byClass[className] = set;
        }

        set.Add(path);
    }

    private void FinalizeRebuild()
    {
        EntryCount = _byClass.Values.Sum(s => s.Count);
        IsBuilt = Source != BuildSource.None && _byClass.Count > 0;

        Log.Information(
            "MCP asset index ready: source={Source}, classes={Classes}, paths={Paths}",
            Source, _byClass.Count, EntryCount);
    }

    public IReadOnlyList<string> QueryByClass(string classPattern, string? pathPrefix, IFileProvider provider, int offset, int limit)
    {
        if (limit <= 0)
            return [];

        var prefix = pathPrefix ?? string.Empty;

        IEnumerable<string> candidates =
            MatchesClassPattern(classPattern)
                ? QueryAllClassesWildcard(classPattern)
                : Enumerable.Empty<string>();

        if (!string.IsNullOrEmpty(prefix))
            candidates = candidates.Where(p => PathMatchesClassIndexPrefix(p, prefix, provider));

        candidates = candidates.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        return candidates.Skip(Math.Max(offset, 0)).Take(limit).ToList();
    }

    /// <summary>
    /// Matches index paths against <paramref name="normalizedPrefix"/>.
    /// When the prefix begins with '/', it is treated as an Unreal logical path (never passed through FixPath upstream).
    /// Those also mirror onto provider layout (/Game/... maps to ProjectName/Content/...) so canonical FixPath keys still match.
    /// </summary>
    public static bool PathMatchesClassIndexPrefix(string indexedPath, string normalizedPrefix, IFileProvider provider)
    {
        if (string.IsNullOrEmpty(normalizedPrefix))
            return true;

        var c = StringComparison.OrdinalIgnoreCase;
        // VFS canonical keys produced by FixPath are usually extension-less and mostly lack a leading '/'.
        if (normalizedPrefix[0] != '/')
            return PhysicalPrefixMatchesIndexedPath(indexedPath, normalizedPrefix, c);

        if (LogicalAssetPathPrefixMatches(indexedPath, normalizedPrefix, c))
            return true;

        foreach (var phys in LogicalPrefixToPhysicalPrefixes(normalizedPrefix, provider))
        {
            if (PhysicalPrefixMatchesIndexedPath(indexedPath, phys, c))
                return true;
        }

        return false;
    }

    private static bool PhysicalPrefixMatchesIndexedPath(string path, string physPrefix, StringComparison c)
    {
        if (physPrefix.Length == 0)
            return true;

        return path.StartsWith(physPrefix + "/", c)
               || path.Equals(physPrefix, c);
    }

    private static bool LogicalAssetPathPrefixMatches(string path, string prefixNorm, StringComparison c)
    {
        if (prefixNorm.Length == 1 && prefixNorm[0] == '/')
            return path.StartsWith('/');

        // Require boundary after /Game and /Engine so /Game never matches /GameplayTags-style paths.
        if (LogicalMountPrefixMatchesStrict(path, prefixNorm, "/Game", c))
            return true;

        if (LogicalMountPrefixMatchesStrict(path, prefixNorm, "/Engine", c))
            return true;

        return path.StartsWith(prefixNorm + "/", c)
               || path.Equals(prefixNorm, c)
               || path.StartsWith(prefixNorm + ".", c);
    }

    private static bool LogicalMountPrefixMatchesStrict(string path, string prefixNorm, string mount, StringComparison c)
    {
        if (!(prefixNorm.Equals(mount, c) || prefixNorm.StartsWith(mount + "/", c)))
            return false;

        if (prefixNorm.Equals(mount, c))
        {
            return path.StartsWith(mount + "/", c)
                   || path.Equals(mount, c)
                   || path.StartsWith(mount + ".", c);
        }

        var tailSpan = prefixNorm.AsSpan(mount.Length).TrimStart('/');
        var recombinedPrefix = tailSpan.Length == 0 ? mount : string.Concat(mount, "/", tailSpan.ToString());
        return path.StartsWith(recombinedPrefix + "/", c)
               || path.Equals(recombinedPrefix, c)
               || path.StartsWith(recombinedPrefix + ".", c);
    }

    /// <summary>Maps /Game/..., /Engine/... logical prefixes to canonical provider tree paths.</summary>
    private static IEnumerable<string> LogicalPrefixToPhysicalPrefixes(string logicalNorm, IFileProvider provider)
    {
        var pn = provider.ProjectName;
        if (!string.IsNullOrEmpty(pn) &&
            (logicalNorm.Equals("/Game", StringComparison.OrdinalIgnoreCase)
             || logicalNorm.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)))
        {
            var tail = logicalNorm.Equals("/Game", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : logicalNorm["/Game/".Length..].Trim('/');
            yield return tail.Length == 0
                ? pn + "/Content"
                : pn + "/Content/" + tail;
        }

        if (logicalNorm.Equals("/Engine", StringComparison.OrdinalIgnoreCase)
            || logicalNorm.StartsWith("/Engine/", StringComparison.OrdinalIgnoreCase))
        {
            var tail = logicalNorm.Equals("/Engine", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : logicalNorm["/Engine/".Length..].Trim('/');
            yield return tail.Length == 0
                ? "Engine"
                : "Engine/" + tail;
        }
    }

    private IEnumerable<string> QueryAllClassesWildcard(string classPattern)
    {
        var trimmed = classPattern.Trim();
        if (trimmed != "*")
        {
            return _byClass
                .Where(kvp => ClassPatternMatches(classPattern, kvp.Key))
                .SelectMany(kvp => kvp.Value);
        }

        return _byClass.SelectMany(kvp => kvp.Value);
    }

    private static bool MatchesClassPattern(string classPattern)
    {
        if (string.IsNullOrWhiteSpace(classPattern))
            return false;

        return true;
    }

    private static bool ClassPatternMatches(string pattern, string className)
    {
        if (pattern.Contains('*'))
        {
            var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(className, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return string.Equals(className, pattern, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<(string ClassName, int Count)> SummarizeKnownClasses(string? pathPrefix, IFileProvider provider)
    {
        var prefix = pathPrefix ?? string.Empty;
        return _byClass
            .Select(kvp =>
            {
                var count = string.IsNullOrEmpty(prefix)
                    ? kvp.Value.Count
                    : kvp.Value.Count(p => PathMatchesClassIndexPrefix(p, prefix, provider));
                return (kvp.Key, count);
            })
            .Where(x => x.count > 0)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(x => x.count)
            .ToList();
    }
}
