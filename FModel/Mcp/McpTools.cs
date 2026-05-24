#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.Utils;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Engine.Curves;
using FModel.Settings;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp;

internal static class McpTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;
    private const int DefaultFolderListingChunk = 200;
    private const int MaxFolderListingChunk = MaxLimit * 4;
    private static readonly IReadOnlyList<McpToolDescriptor> _toolDescriptors = CreateToolDescriptors();
    private static readonly HashSet<string> _toolNames = _toolDescriptors
        .Select(descriptor => descriptor.Name)
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Historical tool ids that still route to their replacement for backward compatibility.</summary>
    private static readonly HashSet<string> _legacyToolAliases = ["asset_list_folder"];

    public static IReadOnlyList<McpToolDescriptor> ToolDescriptors => _toolDescriptors;
    public static bool IsKnownTool(string method) => _toolNames.Contains(method) || _legacyToolAliases.Contains(method);

    public static Task<McpToolResult> DispatchAsync(McpRuntime runtime, string method, JObject parameters, CancellationToken cancellationToken)
    {
        return method switch
        {
            "get_status" => Task.FromResult(GetStatus(runtime)),
            "get_capabilities" => Task.FromResult(GetCapabilities(runtime)),
            "asset_search" => AssetSearchAsync(runtime, parameters, cancellationToken),
            "asset_get_refs" => AssetGetRefsAsync(runtime, parameters, cancellationToken),
            "datatable_rows" => DataTableRowsAsync(runtime, parameters, cancellationToken),
            "datatable_get_row" => DataTableGetRowAsync(runtime, parameters, cancellationToken),
            "blueprint_decompile" => BlueprintDecompileAsync(runtime, parameters, cancellationToken),
            "wwise_event_resolve" => WwiseEventResolveAsync(runtime, parameters, cancellationToken),
            "wwise_wem_lookup" => WwiseWemLookupAsync(runtime, parameters, cancellationToken),
            "asset_search_by_class" => AssetSearchByClassAsync(runtime, parameters, cancellationToken),
            "asset_list_classes" => AssetListClassesAsync(runtime, parameters, cancellationToken),
            "list" => AssetListFolderAsync(runtime, parameters, cancellationToken),
            "asset_list_folder" => AssetListFolderAsync(runtime, parameters, cancellationToken),
            _ => throw new McpException("not_found", $"Unknown MCP method '{method}'.")
        };
    }

    private static McpToolResult GetStatus(McpRuntime runtime)
    {
        var cue4Parse = runtime.CUE4Parse;
        var provider = cue4Parse?.Provider;
        var avfsProvider = provider as AbstractVfsFileProvider;
        var (assetIdxState, assetIdxSource, assetIdxCount) = runtime.SnapshotAssetIndex();
        return new McpToolResult(new
        {
            state = runtime.State switch
            {
                McpState.ProviderInitializing => "provider_initializing",
                McpState.Ready => "ready",
                McpState.Error => "error",
                _ => "listening"
            },
            project_name = provider?.ProjectName ?? string.Empty,
            game_version = provider is null ? string.Empty : $"{provider.Versions.Game} ({provider.Versions.Platform})",
            mounted_vfs_count = avfsProvider?.MountedVfs.Count ?? 0,
            unloaded_vfs_count = avfsProvider?.UnloadedVfs.Count ?? 0,
            file_count = provider?.Files.Count ?? 0,
            mappings_loaded = provider?.MappingsContainer is not null,
            wwise_ready = cue4Parse?.IsWwiseInitialized ?? false,
            endpoint = runtime.Port > 0 ? $"http://127.0.0.1:{runtime.Port}/mcp" : string.Empty,
            asset_index_state = assetIdxState,
            asset_index_source = assetIdxSource,
            asset_index_entry_count = assetIdxCount
        });
    }

    private static McpToolResult GetCapabilities(McpRuntime runtime)
    {
        return new McpToolResult(new
        {
            endpoint = runtime.Port > 0 ? $"http://127.0.0.1:{runtime.Port}/mcp" : string.Empty,
            max_concurrent_requests = Math.Clamp(FModel.Settings.UserSettings.Default.McpMaxConcurrentRequests, 1, 4),
            default_limit = DefaultLimit,
            max_limit = MaxLimit,
            write_enabled = false,
            tools = ToolDescriptors.Select(descriptor => descriptor.Name).ToArray()
        });
    }

    private static async Task<McpToolResult> AssetSearchAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var provider = runtime.CUE4Parse!.Provider;
        var query = parameters.Value<string>("query");
        var regexPattern = parameters.Value<string>("regex");
        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(regexPattern))
            throw new McpException("invalid_params", "asset_search requires 'query' or 'regex'.");

        var prefix = parameters.Value<string>("path_prefix");
        var normalizedPrefix = string.IsNullOrWhiteSpace(prefix) ? null : provider.FixPath(prefix);
        var extensions = ParseExtensions(parameters["ext"]);
        var offset = ParseCursor(parameters.Value<string>("cursor"));
        var limit = ClampLimit(parameters.Value<int?>("limit"));
        var regex = string.IsNullOrWhiteSpace(regexPattern) ? null : new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return await Task.Run(() =>
        {
            var candidates = provider.Files.Values
                .Where(file => normalizedPrefix is null || file.Path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                .Where(file => extensions.Count == 0 || extensions.Contains(file.Extension))
                .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var filtered = candidates.Where(file =>
            {
                if (regex?.IsMatch(file.Path) == true || regex?.IsMatch(file.Name) == true)
                    return true;

                return !string.IsNullOrWhiteSpace(query) &&
                       (file.Path.Contains(query, StringComparison.OrdinalIgnoreCase) || file.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
            }).ToList();

            var page = filtered.Skip(offset).Take(limit).Select(file => new
            {
                path = file.Path,
                name = file.NameWithoutExtension,
                ext = file.Extension,
                size = file.Size
            }).ToList();

            var nextCursor = offset + page.Count < filtered.Count ? (offset + page.Count).ToString() : null;
            return new McpToolResult(new
            {
                matches = page,
                stats = new { scanned = candidates.Count }
            }, nextCursor is not null, nextCursor);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<McpToolResult> AssetGetRefsAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var packagePath = parameters.Value<string>("package_path");
        if (string.IsNullOrWhiteSpace(packagePath))
            throw new McpException("invalid_params", "asset_get_refs requires 'package_path'.");

        var file = runtime.ResolveGameFile(packagePath);
        if (runtime.CUE4Parse!.Provider is not AbstractVfsFileProvider vfsProvider)
            throw new McpException("parse_error", "Current provider does not support package reference scanning.");

        var refs = await runtime.RunPackageTaskAsync(() => vfsProvider.ScanForPackageRefs(file), cancellationToken).ConfigureAwait(false);
        return new McpToolResult(new
        {
            refs = refs.Select(entry => new { path = entry.Path, name = entry.NameWithoutExtension, ext = entry.Extension }).ToList()
        });
    }

    private static async Task<McpToolResult> DataTableRowsAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var path = parameters.Value<string>("uasset_path");
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("invalid_params", "datatable_rows requires 'uasset_path'.");

        var offset = ParseCursor(parameters.Value<string>("cursor"));
        var limit = ClampLimit(parameters.Value<int?>("limit_rows"));

        return await runtime.RunPackageTaskAsync(() =>
        {
            var table = ResolveTable(runtime, path);
            var rowNames = table.RowNames.Skip(offset).Take(limit).ToList();
            var preview = table.RowMap.Where(kvp => rowNames.Contains(kvp.Key)).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            var nextCursor = offset + rowNames.Count < table.RowNames.Count ? (offset + rowNames.Count).ToString() : null;
            return new McpToolResult(new
            {
                row_struct = table.RowStruct,
                row_names = rowNames,
                preview_rows = preview
            }, nextCursor is not null, nextCursor);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<McpToolResult> DataTableGetRowAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var path = parameters.Value<string>("uasset_path");
        var rowKey = parameters.Value<string>("row_key");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(rowKey))
            throw new McpException("invalid_params", "datatable_get_row requires 'uasset_path' and 'row_key'.");

        var comparison = parameters.Value<string>("comparison") == "ordinal" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return await runtime.RunPackageTaskAsync(() =>
        {
            var table = ResolveTable(runtime, path);
            var match = table.RowMap.FirstOrDefault(kvp => kvp.Key.Equals(rowKey, comparison));
            if (string.IsNullOrEmpty(match.Key))
                throw new McpException("not_found", $"Row '{rowKey}' was not found.");

            return new McpToolResult(new
            {
                row_struct = table.RowStruct,
                row = match.Value
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<McpToolResult> BlueprintDecompileAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var path = parameters.Value<string>("uasset_path");
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("invalid_params", "blueprint_decompile requires 'uasset_path'.");

        var file = runtime.ResolveGameFile(path);
        var maxChars = Math.Clamp(parameters.Value<int?>("max_chars") ?? 50000, 1000, 500000);
        var cppPseudo = await runtime.RunPackageTaskAsync(() => runtime.CUE4Parse!.DecompileToPseudo(file), cancellationToken).ConfigureAwait(false);
        var truncated = cppPseudo.Length > maxChars;
        if (truncated)
            cppPseudo = cppPseudo[..maxChars];

        return new McpToolResult(new
        {
            cpp_pseudo = cppPseudo,
            truncated
        }, truncated);
    }

    private static async Task<McpToolResult> WwiseEventResolveAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var path = parameters.Value<string>("event_uasset_path");
        if (string.IsNullOrWhiteSpace(path))
            throw new McpException("invalid_params", "wwise_event_resolve requires 'event_uasset_path'.");

        var offset = ParseCursor(parameters.Value<string>("cursor"));
        var limit = ClampLimit(parameters.Value<int?>("limit") ?? 100);
        return await runtime.RunPackageTaskAsync(() =>
        {
            var audioEvent = runtime.CUE4Parse!.LoadFirstExport<UAkAudioEvent>(path)
                             ?? throw new McpException("not_found", $"No UAkAudioEvent export was found in '{path}'.");

            var sounds = runtime.CUE4Parse.WwiseProvider.ExtractAudioEventSounds(audioEvent);
            var page = sounds.Skip(offset).Take(limit).Select(sound => new
            {
                wem_id = TryParseWemId(sound.OutputPath),
                output_path = sound.OutputPath,
                extension = sound.Extension,
                language = TryParseLanguage(sound.OutputPath)
            }).ToList();

            var nextCursor = offset + page.Count < sounds.Count ? (offset + page.Count).ToString() : null;
            return new McpToolResult(new
            {
                wems = page,
                stats = new { count = sounds.Count }
            }, nextCursor is not null, nextCursor);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Task<McpToolResult> AssetSearchByClassAsync(McpRuntime runtime, JObject parameters, CancellationToken _)
    {
        if (!UserSettings.Default.EnableMcp)
            throw new McpException("feature_disabled", "MCP integrations are disabled in settings.");

        var classPattern = parameters.Value<string>("class_name");
        if (string.IsNullOrWhiteSpace(classPattern))
            throw new McpException("invalid_params", "asset_search_by_class requires 'class_name'.");

        var (state, _, _) = runtime.SnapshotAssetIndex();
        if (state is "building")
            throw new McpException("index_building", "Asset class index is still building.");

        var index = runtime.AssetIndex ?? throw ResolveClassIndexUnavailable(state);

        var provider = runtime.CUE4Parse!.Provider;
        var normalizedPrefix = NormalizeClassIndexPathPrefix(provider, parameters.Value<string>("path_prefix"));

        var offset = ParseCursor(parameters.Value<string>("cursor"));
        var limit = ClampLimit(parameters.Value<int?>("limit"));
        var matches = index.QueryByClass(classPattern.Trim(), normalizedPrefix, provider, offset, limit);

        string? nextCursor = null;
        var nextOffset = offset + matches.Count;
        if (matches.Count == limit &&
            index.QueryByClass(classPattern.Trim(), normalizedPrefix, provider, nextOffset, 1).Count > 0)
        {
            nextCursor = nextOffset.ToString(System.Globalization.NumberFormatInfo.InvariantInfo);
        }

        return Task.FromResult(new McpToolResult(new
        {
            matches,
            stats = new
            {
                offset,
                requested_limit = limit,
                returned_count = matches.Count,
                snapshot_state = state
            }
        }, nextCursor is not null, nextCursor));
    }

    private static Task<McpToolResult> AssetListClassesAsync(McpRuntime runtime, JObject parameters, CancellationToken _)
    {
        if (!UserSettings.Default.EnableMcp)
            throw new McpException("feature_disabled", "MCP integrations are disabled in settings.");

        var (state, source, _) = runtime.SnapshotAssetIndex();
        if (state is "building")
            throw new McpException("index_building", "Asset class index is still building.");

        var index = runtime.AssetIndex ?? throw ResolveClassIndexUnavailable(state);

        var provider = runtime.CUE4Parse!.Provider;
        var normalizedPrefix = NormalizeClassIndexPathPrefix(provider, parameters.Value<string>("path_prefix"));

        var offset = ParseCursor(parameters.Value<string>("cursor"));
        var limit = Math.Clamp(parameters.Value<int?>("limit_classes") ?? DefaultLimit * 10, 1, MaxLimit * 10);
        var summarized = index.SummarizeKnownClasses(normalizedPrefix, provider);
        var page = summarized.Skip(offset).Take(limit).Select(tuple => new
        {
            class_name = tuple.ClassName,
            path_count = tuple.Count
        }).ToList();

        string? nextCursor = null;
        var nextOffset = offset + page.Count;
        if (page.Count == limit && summarized.Count > nextOffset)
            nextCursor = nextOffset.ToString(System.Globalization.NumberFormatInfo.InvariantInfo);

        return Task.FromResult(new McpToolResult(new
        {
            classes = page,
            stats = new
            {
                filtered_class_count = summarized.Count,
                offset,
                snapshot_state = state,
                snapshot_source = source
            }
        }, nextCursor is not null, nextCursor));
    }

    private static async Task<McpToolResult> AssetListFolderAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var providerRaw = runtime.CUE4Parse?.Provider ?? throw new McpException("not_ready", "Provider is not ready yet.");
        if (providerRaw is not AbstractFileProvider provider)
            throw new McpException("parse_error", "Current provider does not support filesystem listing.");

        var rawFolder = parameters.Value<string>("folder_path") ?? string.Empty;

        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                string normalizedFolder;
                try
                {
                    normalizedFolder = NormalizeVirtualFolderPrefix(provider, rawFolder);
                }
                catch (Exception ex)
                {
                    throw new McpException("invalid_params", $"Invalid folder_path: {ex.GetBaseException().Message}");
                }

                var comparison = provider.StringComparison;

                var folderDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var assetsByPath = new Dictionary<string, GameFile>(provider.PathComparer);
                long scannedCandidates = 0;

                foreach (var kvp in provider.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scannedCandidates++;

                    if (!IsStrictVirtualChild(kvp.Key, normalizedFolder, comparison))
                        continue;

                    ClassifyListingEntry(kvp.Key, kvp.Value, normalizedFolder, folderDisplay, assetsByPath);
                }

                var folderNamesSorted = folderDisplay.Values.OrderBy(n => n, provider.PathComparer).ToList();

                static int ParseNamedCursor(JObject p, string name) => ParseCursor(p.Value<string>(name));
                static int ClampChunk(int? v) => Math.Clamp(v ?? DefaultFolderListingChunk, 1, MaxFolderListingChunk);

                var foldersSkip = ParseNamedCursor(parameters, "folders_cursor");
                var assetsSkip = ParseNamedCursor(parameters, "assets_cursor");
                var foldersTake = ClampChunk(parameters.Value<int?>("folders_limit"));
                var assetsTake = ClampChunk(parameters.Value<int?>("assets_limit"));

                var foldersPage = folderNamesSorted.Skip(foldersSkip).Take(foldersTake).Select(name => new
                {
                    name,
                    folder_path = normalizedFolder.Length == 0 ? name : $"{normalizedFolder}/{name}"
                }).ToList();

                var assetsSorted = assetsByPath
                    .Values
                    .OrderBy(file => file.Path, provider.PathComparer)
                    .ToList();

                var assetsPage = assetsSorted.Skip(assetsSkip).Take(assetsTake).Select(file => new
                {
                    path = file.Path,
                    name = file.NameWithoutExtension,
                    ext = file.Extension,
                    size = file.Size
                }).ToList();

                var truncatedFolders = foldersSkip + foldersPage.Count < folderNamesSorted.Count;
                var truncatedAssets = assetsSkip + assetsPage.Count < assetsSorted.Count;

                var nextFc = foldersSkip + foldersPage.Count;
                var nextAc = assetsSkip + assetsPage.Count;
                string? compositeNext = truncatedFolders || truncatedAssets ? $"{nextFc}|{nextAc}" : null;

                return new McpToolResult(new
                {
                    folder_path_normalized = normalizedFolder,
                    folders = foldersPage,
                    assets = assetsPage,
                    continuation = truncatedFolders || truncatedAssets
                        ? new
                        {
                            folders_cursor_next = truncatedFolders ? nextFc.ToString(System.Globalization.NumberFormatInfo.InvariantInfo) : foldersSkip.ToString(System.Globalization.NumberFormatInfo.InvariantInfo),
                            assets_cursor_next = truncatedAssets ? nextAc.ToString(System.Globalization.NumberFormatInfo.InvariantInfo) : assetsSkip.ToString(System.Globalization.NumberFormatInfo.InvariantInfo)
                        }
                        : null,
                    stats = new
                    {
                        scanned_dictionary_entries = scannedCandidates,
                        immediate_folder_count = folderNamesSorted.Count,
                        immediate_asset_count = assetsSorted.Count,
                        truncated_folders = truncatedFolders,
                        truncated_assets = truncatedAssets
                    }
                }, truncatedFolders || truncatedAssets, compositeNext);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpException("internal_error", ex.GetBaseException().Message);
        }
    }

    private static string NormalizeVirtualFolderPrefix(AbstractFileProvider provider, string raw)
    {
        var path = raw.Replace('\\', '/').Trim().Trim('/');
        while (path.Length > 0 && path[0] == '/')
            path = path[1..];

        if (path.Length > 0)
        {
            var lastPart = path.SubstringAfterLast('/');
            if (lastPart.Contains('.', StringComparison.Ordinal) &&
                lastPart.SubstringBefore('.') == lastPart.SubstringAfter('.'))
                path = string.Concat(path.SubstringBeforeWithLast('/'), lastPart.SubstringBefore('.'));
        }

        if (path.Length == 0)
            return path;

        var ret = path;
        var comparer = provider.PathComparer;
        var root = path.SubstringBefore('/');
        var tree = path.SubstringAfter('/');
        if (comparer.Equals(root, "Game") || comparer.Equals(root, "Engine"))
        {
            var projectName = comparer.Equals(root, "Engine") ? "Engine" : provider.ProjectName;
            var root2 = tree.SubstringBefore('/');
            if (comparer.Equals(root2, "Config") ||
                comparer.Equals(root2, "Content") ||
                comparer.Equals(root2, "Plugins"))
            {
                ret = string.Concat(projectName.AsSpan(), "/".AsSpan(), tree.AsSpan());
            }
            else
            {
                ret = string.Concat(projectName, "/Content/", tree);
            }
        }
        else if (comparer.Equals(root, provider.ProjectName))
        {
            // Already mounted using the canonical project prefix.
        }
        else if (provider.VirtualPaths.TryGetValue(root, out var mappedRoot))
        {
            ret = string.Concat(mappedRoot.AsSpan(), "/Content/".AsSpan(), tree.AsSpan());
        }
        else if (comparer.Equals(provider.ProjectName, "FortniteGame"))
        {
            ret = string.Concat(provider.ProjectName.AsSpan(), $"/Plugins/GameFeatures/{root}/Content/".AsSpan(), tree.AsSpan());
        }

        return ret;
    }

    private static bool IsStrictVirtualChild(string fullPath, string normalizedFolderPrefix, StringComparison comparison)
    {
        if (normalizedFolderPrefix.Length == 0)
            return fullPath.Length > 0;

        if (!fullPath.StartsWith(normalizedFolderPrefix, comparison))
            return false;

        if (fullPath.Length <= normalizedFolderPrefix.Length)
            return false;

        return fullPath[normalizedFolderPrefix.Length] == '/';
    }

    private static void ClassifyListingEntry(string fullPath,
        GameFile file,
        string normalizedFolderPrefix,
        IDictionary<string, string> folderDisplay,
        IDictionary<string, GameFile> assetsByPath)
    {
        var relative = normalizedFolderPrefix.Length == 0
            ? fullPath
            : fullPath[(normalizedFolderPrefix.Length + 1)..];

        var slash = relative.IndexOf('/');
        if (slash >= 0)
        {
            var segment = relative[..slash];
            if (segment.Length > 0)
                folderDisplay[segment] = segment;

            return;
        }

        if (relative.Length > 0)
            assetsByPath[fullPath] = file;
    }

    private static McpException ResolveClassIndexUnavailable(string snapshotState)
    {
        if (snapshotState is "failed")
            return new McpException("index_failed", "Asset class index could not be built for this workspace.");

        if (snapshotState is "building")
            return new McpException("index_building", "Asset class index is still building.");

        return new McpException("index_none", "Asset class index has not completed yet.");
    }

    private static async Task<McpToolResult> WwiseWemLookupAsync(McpRuntime runtime, JObject parameters, CancellationToken cancellationToken)
    {
        var wemId = parameters.Value<uint?>("wem_id");
        if (!wemId.HasValue)
            throw new McpException("invalid_params", "wwise_wem_lookup requires 'wem_id'.");

        var candidates = await runtime.RunPackageTaskAsync(() => runtime.CUE4Parse!.WwiseProvider.GetWemCandidates(wemId.Value), cancellationToken).ConfigureAwait(false);
        return new McpToolResult(new
        {
            candidates = candidates.Select(candidate => new
            {
                output_path = candidate.OutputPath,
                source = candidate.Source
            }).ToList()
        });
    }

    private static ResolvedTable ResolveTable(McpRuntime runtime, string path)
    {
        var dataTable = runtime.CUE4Parse!.LoadFirstExport<UDataTable>(path);
        if (dataTable is not null)
        {
            return new ResolvedTable(
                dataTable.RowStructName,
                dataTable.RowMap.Keys.Where(name => !name.IsNone).Select(name => name.Text).ToList(),
                dataTable.RowMap.Where(kvp => !kvp.Key.IsNone).ToDictionary(kvp => kvp.Key.Text, kvp => (object?) kvp.Value));
        }

        var curveTable = runtime.CUE4Parse.LoadFirstExport<UCurveTable>(path);
        if (curveTable is not null)
        {
            var rows = curveTable.RowMap.Where(kvp => !kvp.Key.IsNone).ToDictionary(
                kvp => kvp.Key.Text,
                kvp => (object?) (curveTable.TryFindCurve(kvp.Key, out var curve, false) ? curve : kvp.Value));
            return new ResolvedTable(curveTable.CurveTableMode.ToString(), rows.Keys.ToList(), rows);
        }

        throw new McpException("parse_error", $"'{path}' does not contain a DataTable or CurveTable export.");
    }

    private static HashSet<string> ParseExtensions(JToken? token)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (token is JValue value && value.Type == JTokenType.String)
        {
            extensions.Add(value.ToString().TrimStart('.'));
        }
        else if (token is JArray array)
        {
            foreach (var item in array.Values<string>())
            {
                if (!string.IsNullOrWhiteSpace(item))
                    extensions.Add(item.TrimStart('.'));
            }
        }

        return extensions;
    }

    private static int ParseCursor(string? cursor) => int.TryParse(cursor, out var offset) && offset >= 0 ? offset : 0;
    /// <summary>
    /// Index prefix used by <see cref="McpAssetIndex"/>: if <paramref name="rawPrefix"/> normalizes to a string that starts with '/',
    /// treat it as Unreal logical paths (never run through FixPath). Otherwise normalize as VFS file keys via FixPath.
    /// </summary>
    private static string? NormalizeClassIndexPathPrefix(IFileProvider provider, string? rawPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawPrefix))
            return null;

        var t = rawPrefix.Trim().Replace('\\', '/');
        while (t.Contains("//", StringComparison.Ordinal))
            t = t.Replace("//", "/", StringComparison.Ordinal);

        while (t.Length > 1 && t.EndsWith('/'))
            t = t[..^1];

        if (t.Length == 0)
            return null;

        if (t.StartsWith('/'))
            return t;

        try
        {
            return provider.FixPath(t);
        }
        catch
        {
            return t;
        }
    }

    private static int ClampLimit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    private static uint? TryParseWemId(string outputPath)
    {
        var fileName = Path.GetFileNameWithoutExtension(outputPath);
        if (uint.TryParse(fileName, out var id))
            return id;

        var match = Regex.Match(fileName, @"\((\d+)\)\s*$");
        return match.Success && uint.TryParse(match.Groups[1].Value, out id) ? id : null;
    }

    private static string? TryParseLanguage(string outputPath)
    {
        var fileName = Path.GetFileNameWithoutExtension(outputPath);
        var match = Regex.Match(fileName, @"\(([^()]+)\)\s*$");
        if (!match.Success || uint.TryParse(match.Groups[1].Value, out _))
            return null;

        return match.Groups[1].Value;
    }

    private static IReadOnlyList<McpToolDescriptor> CreateToolDescriptors()
    {
        return
        [
            new McpToolDescriptor(
                "get_status",
                "Return current provider readiness, project metadata and endpoint information.",
                CreateSchema()),
            new McpToolDescriptor(
                "get_capabilities",
                "Return tool capability metadata, limits and endpoint details.",
                CreateSchema()),
            new McpToolDescriptor(
                "asset_search",
                "Search package files by query or regex with optional pagination and extension filters.",
                CreateSchema(
                    new JObject
                    {
                        ["query"] = new JObject { ["type"] = "string" },
                        ["regex"] = new JObject { ["type"] = "string" },
                        ["path_prefix"] = new JObject { ["type"] = "string" },
                        ["ext"] = new JObject
                        {
                            ["oneOf"] = new JArray
                            {
                                new JObject { ["type"] = "string" },
                                new JObject
                                {
                                    ["type"] = "array",
                                    ["items"] = new JObject { ["type"] = "string" }
                                }
                            }
                        },
                        ["limit"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLimit, ["default"] = DefaultLimit },
                        ["cursor"] = new JObject { ["type"] = "string" },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    })),
            new McpToolDescriptor(
                "asset_get_refs",
                "Find package references for a specific asset package path.",
                CreateSchema(
                    new JObject
                    {
                        ["package_path"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("package_path"))),
            new McpToolDescriptor(
                "asset_search_by_class",
                "Search indexed package paths by Unreal asset class name (supports * wildcards); requires a ready asset_index_state.",
                CreateSchema(
                    new JObject
                    {
                        ["class_name"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["path_prefix"] = new JObject
                        {
                            ["type"] = "string",
                            ["description"] = "Starts with '/' = Unreal logical path ( /Game..., /Engine... ); matches AssetRegistry strings and mirrored ProjectName/Content (or Engine) canonical keys. Otherwise uses FixPath."
                        },
                        ["limit"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLimit, ["default"] = DefaultLimit },
                        ["cursor"] = new JObject { ["type"] = "string" },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("class_name"))),
            new McpToolDescriptor(
                "asset_list_classes",
                "Enumerate known asset classes in the MCP index together with filtered path counts.",
                CreateSchema(
                    new JObject
                    {
                        ["path_prefix"] = new JObject
                        {
                            ["type"] = "string",
                            ["description"] = "Starts with '/' = logical Unreal prefix (same rules as asset_search_by_class)"
                        },
                        ["limit_classes"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLimit * 10, ["default"] = DefaultLimit * 10 },
                        ["cursor"] = new JObject { ["type"] = "string" },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    })),
            new McpToolDescriptor(
                "list",
                "List immediate child virtual folders plus file entries beneath folder_path within the mounted provider filesystem. (Alias: asset_list_folder.)",
                CreateSchema(
                    new JObject
                    {
                        ["folder_path"] = new JObject
                        {
                            ["type"] = "string",
                            ["description"] = "Virtual directory prefix (omit or use \"\" for vfs root)."
                        },
                        ["folders_cursor"] = new JObject { ["type"] = "string" },
                        ["assets_cursor"] = new JObject { ["type"] = "string" },
                        ["folders_limit"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxFolderListingChunk, ["default"] = DefaultFolderListingChunk },
                        ["assets_limit"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxFolderListingChunk, ["default"] = DefaultFolderListingChunk },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    })),
            new McpToolDescriptor(
                "datatable_rows",
                "List DataTable or CurveTable row names and optional preview rows with pagination.",
                CreateSchema(
                    new JObject
                    {
                        ["uasset_path"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["limit_rows"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLimit, ["default"] = DefaultLimit },
                        ["cursor"] = new JObject { ["type"] = "string" },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("uasset_path"))),
            new McpToolDescriptor(
                "datatable_get_row",
                "Return one row from a DataTable or CurveTable by row key.",
                CreateSchema(
                    new JObject
                    {
                        ["uasset_path"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["row_key"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["comparison"] = new JObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JArray("ordinal", "ordinal_ignore_case"),
                            ["default"] = "ordinal_ignore_case"
                        },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("uasset_path", "row_key"))),
            new McpToolDescriptor(
                "blueprint_decompile",
                "Decompile a blueprint package into pseudo C++ text.",
                CreateSchema(
                    new JObject
                    {
                        ["uasset_path"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["max_chars"] = new JObject { ["type"] = "integer", ["minimum"] = 1000, ["maximum"] = 500000, ["default"] = 50000 },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000, ["default"] = 60000 }
                    },
                    new JArray("uasset_path"))),
            new McpToolDescriptor(
                "wwise_event_resolve",
                "Resolve Wwise event packages into candidate wem outputs with pagination.",
                CreateSchema(
                    new JObject
                    {
                        ["event_uasset_path"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
                        ["limit"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaxLimit, ["default"] = 100 },
                        ["cursor"] = new JObject { ["type"] = "string" },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("event_uasset_path"))),
            new McpToolDescriptor(
                "wwise_wem_lookup",
                "Find candidate source mappings by wem id.",
                CreateSchema(
                    new JObject
                    {
                        ["wem_id"] = new JObject { ["type"] = "integer", ["minimum"] = 0 },
                        ["timeout_ms"] = new JObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 300000 }
                    },
                    new JArray("wem_id")))
        ];
    }

    private static JObject CreateSchema(JObject? properties = null, JArray? required = null)
    {
        var schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = properties ?? new JObject(),
            ["additionalProperties"] = false
        };

        if (required is { Count: > 0 })
            schema["required"] = required;

        return schema;
    }

    private sealed record ResolvedTable(string? RowStruct, IReadOnlyList<string> RowNames, IReadOnlyDictionary<string, object?> RowMap);
}

internal sealed record McpToolDescriptor(string Name, string Description, JObject InputSchema);
