#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Engine.Curves;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp;

internal static class McpTools
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 500;
    private static readonly IReadOnlyList<McpToolDescriptor> _toolDescriptors = CreateToolDescriptors();
    private static readonly HashSet<string> _toolNames = _toolDescriptors
        .Select(descriptor => descriptor.Name)
        .ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<McpToolDescriptor> ToolDescriptors => _toolDescriptors;
    public static bool IsKnownTool(string method) => _toolNames.Contains(method);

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
            _ => throw new McpException("not_found", $"Unknown MCP method '{method}'.")
        };
    }

    private static McpToolResult GetStatus(McpRuntime runtime)
    {
        var cue4Parse = runtime.CUE4Parse;
        var provider = cue4Parse?.Provider;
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
            mounted_vfs_count = provider?.MountedVfs.Count ?? 0,
            unloaded_vfs_count = provider?.UnloadedVfs.Count ?? 0,
            file_count = provider?.Files.Count ?? 0,
            mappings_loaded = provider?.MappingsContainer is not null,
            wwise_ready = cue4Parse?.IsWwiseInitialized ?? false,
            endpoint = runtime.Port > 0 ? $"http://127.0.0.1:{runtime.Port}/mcp" : string.Empty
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
