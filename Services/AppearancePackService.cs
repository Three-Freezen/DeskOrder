using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DesktopZones.Helpers;
using DesktopZones.Models;

namespace DesktopZones.Services;

/// <summary>外观包校验结果。空 <see cref="Errors"/> 且至少一项内容 = 可安装。</summary>
public sealed class AppearancePackValidation
{
    public List<string> Errors { get; } = new();
    public List<AcrylicHelper.GlassMaterialRecipe> Materials { get; } = new();
    public List<AppearancePresetImport> Presets { get; } = new();
    public List<AppearanceFaceImport> Faces { get; } = new();
    public List<AppearanceVisualizerImport> Visualizers { get; } = new();
    public List<AppearanceCalendarStyleImport> CalendarStyles { get; } = new();

    public int MaterialCount => Materials.Count;
    public int PresetCount => Presets.Count;
    public int FaceCount => Faces.Count;
    public int VisualizerCount => Visualizers.Count;
    public int CalendarStyleCount => CalendarStyles.Count;
    public bool Ok => Errors.Count == 0;
}

/// <summary>一条待导入的预设（已解析出目标类型与包内绝对路径）。</summary>
public sealed class AppearancePresetImport
{
    public PresetKind Kind { get; init; }
    public string Path { get; init; } = "";
    public string DeclaredKind { get; init; } = "";
}

/// <summary>校验通过的一条面盘声明；Refresh 时再补插件名。</summary>
public sealed class AppearanceFaceImport
{
    public required string Key { get; init; }
    public required string FaceId { get; init; }
    public required LocalizedText Name { get; init; }
    public required string Path { get; init; }
    public required ClockFaceSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
}

/// <summary>校验通过的一条像素律动声明；Refresh 时再补插件名。</summary>
public sealed class AppearanceVisualizerImport
{
    public required string Key { get; init; }
    public required string VisualizerId { get; init; }
    public required LocalizedText Name { get; init; }
    public required string Path { get; init; }
    public required PixelVisualizerSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
}

/// <summary>A validated calendar style declaration (plugin name is filled on Refresh).</summary>
public sealed class AppearanceCalendarStyleImport
{
    public required string Key { get; init; }
    public required string StyleId { get; init; }
    public required LocalizedText Name { get; init; }
    public required string Path { get; init; }
    public required CalendarStyleSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
}

/// <summary>A registered plugin calendar style (dropdown + calendar window share it).</summary>
public sealed class CalendarStylePackEntry
{
    public required string Key { get; init; }
    public required string PluginId { get; init; }
    public required string PluginName { get; init; }
    public required string StyleId { get; init; }
    public required string DisplayName { get; init; }
    public required string SpecPath { get; init; }
    public required CalendarStyleSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
    public DateTime Stamp { get; init; }

    /// <summary>Dropdown label: "style · plugin".</summary>
    public string DropdownLabel => string.IsNullOrWhiteSpace(PluginName)
        ? DisplayName : $"{DisplayName} · {PluginName}";
}

/// <summary>已注册的插件面盘（下拉框/时钟窗口共用）。</summary>
public sealed class ClockFacePackEntry
{
    public required string Key { get; init; }
    public required string PluginId { get; init; }
    public required string PluginName { get; init; }
    public required string FaceId { get; init; }
    public required string DisplayName { get; init; }
    public required string SpecPath { get; init; }
    public required ClockFaceSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
    public DateTime Stamp { get; init; }

    /// <summary>下拉框显示“面盘名 · 插件名”。</summary>
    public string DropdownLabel => string.IsNullOrWhiteSpace(PluginName)
        ? DisplayName : $"{DisplayName} · {PluginName}";
}

/// <summary>已注册的像素律动样式（属性面板下拉 / 播放器渲染共用）。</summary>
public sealed class PixelVisualizerPackEntry
{
    public required string Key { get; init; }
    public required string PluginId { get; init; }
    public required string PluginName { get; init; }
    public required string VisualizerId { get; init; }
    public required string DisplayName { get; init; }
    public required string SpecPath { get; init; }
    public required PixelVisualizerSpec Spec { get; init; }
    public string? PreviewPath { get; init; }
    public DateTime Stamp { get; init; }

    /// <summary>下拉框显示「样式名 · 插件名」。</summary>
    public string DropdownLabel => string.IsNullOrWhiteSpace(PluginName)
        ? DisplayName : $"{DisplayName} · {PluginName}";
}

/// <summary>
/// 外观包（<c>kind=appearance</c>）的校验、材质注册与预设导入。
///
/// 纯数据：不执行代码。材质映射到 <see cref="AcrylicHelper.GlassMaterialRecipe"/>，
/// 安装后出现在「外观 → 材质」下拉框；预设复制进 <c>Presets\&lt;kind&gt;\</c>，
/// 安装后出现在对应「加载预设」列表。两者都**不自动改现有对象**，停用/卸载即撤销。
/// </summary>
public sealed class AppearancePackService
{
    public static AppearancePackService Instance { get; } = new();

    AppearancePackService() { }

    public const int MaxMaterials = 32;
    public const int MaxPresets = 32;
    public const int MaxFaces = 16;
    public const int MaxVisualizers = 8;
    public const int MaxCalendarStyles = 8;
    public const long MaxFileBytes = 2 * 1024 * 1024;
    const int MaxReportedErrors = 20;

    static readonly Regex MaterialIdRe = new("^[a-z0-9][a-z0-9.-]{1,31}$", RegexOptions.Compiled);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    readonly Dictionary<string, AcrylicHelper.GlassMaterialRecipe> _materials =
        new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ClockFacePackEntry> _faces =
        new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, PixelVisualizerPackEntry> _visualizers =
        new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, CalendarStylePackEntry> _calendarStyles =
        new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (int Materials, int Presets, int Faces)> _summaries =
        new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, int> _visualizerCounts = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已注册的包内材质（key = <c>pack:&lt;pluginId&gt;:&lt;id&gt;</c>）。</summary>
    public IReadOnlyList<AcrylicHelper.GlassMaterialRecipe> Materials =>
        _materials.Values.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>已注册的插件面盘（key = <c>pack:&lt;pluginId&gt;:&lt;faceId&gt;</c>）。</summary>
    public IReadOnlyList<ClockFacePackEntry> Faces =>
        _faces.Values.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>已注册的像素律动样式（key = <c>pack:&lt;pluginId&gt;:&lt;styleId&gt;</c>）。</summary>
    public IReadOnlyList<PixelVisualizerPackEntry> Visualizers =>
        _visualizers.Values.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>面盘目录变化（安装/停用/卸载）。时钟下拉框和已显示的时钟窗口按它刷新。</summary>
    public event Action? FacesChanged;

    /// <summary>律动样式目录变化（安装/停用/卸载）。播放器下拉框与已显示的播放器按它刷新。</summary>
    public event Action? VisualizersChanged;

    /// <summary>已注册的插件日历样式（key = <c>pack:&lt;pluginId&gt;:&lt;styleId&gt;</c>）。</summary>
    public IReadOnlyList<CalendarStylePackEntry> CalendarStyles =>
        _calendarStyles.Values.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>日历样式目录变化（安装/停用/卸载）。日历下拉框与已显示的日历窗口按它刷新。</summary>
    public event Action? CalendarStylesChanged;

    /// <summary>包 id →（材质数，预设数，面盘数），用于已安装列表/详情。</summary>
    public (int Materials, int Presets, int Faces)? GetSummary(string pluginId)
        => _summaries.TryGetValue(pluginId, out var summary) ? summary : null;

    /// <summary>包 id → 律动样式数（不在 <see cref="GetSummary"/> 里，避免动市场 UI 的元组签名）。</summary>
    public int GetVisualizerCount(string pluginId)
        => _visualizerCounts.TryGetValue(pluginId, out var count) ? count : 0;

    public ClockFacePackEntry? FindFace(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return _faces.TryGetValue(key, out var face) ? face : null;
    }

    public PixelVisualizerPackEntry? FindVisualizer(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return _visualizers.TryGetValue(key, out var entry) ? entry : null;
    }

    public CalendarStylePackEntry? FindCalendarStyle(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return _calendarStyles.TryGetValue(key, out var style) ? style : null;
    }

    /// <summary>某个包的日历样式数量（详情页展示用；不改 GetSummary 的元组签名）。</summary>
    public int GetCalendarStyleCount(string pluginId)
        => _calendarStyles.Values.Count(s => string.Equals(s.PluginId, pluginId,
            StringComparison.OrdinalIgnoreCase));

    /// <summary>包 id → 加载错误。</summary>
    public IReadOnlyDictionary<string, string> Errors => _errors;

    public AcrylicHelper.GlassMaterialRecipe? FindMaterial(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return _materials.TryGetValue(key, out var recipe) ? recipe : null;
    }

    // ── 刷新材质注册表 ──

    /// <summary>按插件记录重建材质/面盘表（启动/安装/卸载/启停都走这里）。</summary>
    public bool Refresh(IEnumerable<PluginRecord> records, bool pluginsEnabled)
    {
        var next = new Dictionary<string, AcrylicHelper.GlassMaterialRecipe>(StringComparer.OrdinalIgnoreCase);
        var nextFaces = new Dictionary<string, ClockFacePackEntry>(StringComparer.OrdinalIgnoreCase);
        var nextVisualizers = new Dictionary<string, PixelVisualizerPackEntry>(StringComparer.OrdinalIgnoreCase);
        var visualizerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nextStyles = new Dictionary<string, CalendarStylePackEntry>(StringComparer.OrdinalIgnoreCase);
        var summaries = new Dictionary<string, (int, int, int)>(StringComparer.OrdinalIgnoreCase);
        var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (pluginsEnabled)
        {
            foreach (var record in records)
            {
                if (record.KindValue != PluginKind.Appearance || !record.Enabled) continue;
                var dir = PluginPaths.VersionDir(record.Id, record.Version);
                if (!Directory.Exists(dir))
                {
                    errors[record.Id] = "files are missing; reinstall the appearance pack";
                    continue;
                }
                var manifest = PluginPackages.ReadManifest(dir, out var manifestError);
                if (manifest == null || manifest.KindValue != PluginKind.Appearance)
                {
                    errors[record.Id] = manifestError ?? "plugin.json is not an appearance pack";
                    continue;
                }
                AppearancePackValidation validation;
                try
                {
                    validation = Validate(dir, manifest);
                }
                catch (Exception ex)
                {
                    errors[record.Id] = "face validation failed: " + ex.Message;
                    DzTrace.Always($"[ClockFace] pack '{record.Id}' validation threw: {ex.Message}");
                    continue;
                }
                if (!validation.Ok)
                {
                    errors[record.Id] = string.Join("; ", validation.Errors.Take(3));
                    DzTrace.Always($"[ClockFace] pack '{record.Id}' invalid: {errors[record.Id]}");
                    continue;
                }
                foreach (var recipe in validation.Materials) next[recipe.Key] = recipe;
                var pluginName = manifest.Name?.Get(LocalizationService.Instance.CurrentLanguage);
                if (string.IsNullOrWhiteSpace(pluginName)) pluginName = manifest.Id;
                foreach (var style in validation.CalendarStyles)
                {
                    var styleDisplay = style.Name.Get(LocalizationService.Instance.CurrentLanguage);
                    if (string.IsNullOrWhiteSpace(styleDisplay)) styleDisplay = style.StyleId;
                    DateTime styleStamp;
                    try { styleStamp = File.GetLastWriteTimeUtc(style.Path); }
                    catch { styleStamp = default; }
                    nextStyles[style.Key] = new CalendarStylePackEntry
                    {
                        Key = style.Key,
                        PluginId = record.Id,
                        PluginName = pluginName!,
                        StyleId = style.StyleId,
                        DisplayName = styleDisplay,
                        SpecPath = style.Path,
                        Spec = style.Spec,
                        PreviewPath = style.PreviewPath,
                        Stamp = styleStamp,
                    };
                }
                foreach (var face in validation.Faces)
                {
                    var display = face.Name.Get(LocalizationService.Instance.CurrentLanguage);
                    if (string.IsNullOrWhiteSpace(display)) display = face.FaceId;
                    DateTime stamp;
                    try { stamp = File.GetLastWriteTimeUtc(face.Path); }
                    catch { stamp = default; }
                    nextFaces[face.Key] = new ClockFacePackEntry
                    {
                        Key = face.Key,
                        PluginId = record.Id,
                        PluginName = pluginName!,
                        FaceId = face.FaceId,
                        DisplayName = display,
                        SpecPath = face.Path,
                        Spec = face.Spec,
                        PreviewPath = face.PreviewPath,
                        Stamp = stamp,
                    };
                }
                summaries[record.Id] = (validation.MaterialCount, validation.PresetCount,
                    validation.FaceCount);
                visualizerCounts[record.Id] = validation.VisualizerCount;
                foreach (var visualizer in validation.Visualizers)
                {
                    var display = visualizer.Name.Get(LocalizationService.Instance.CurrentLanguage);
                    if (string.IsNullOrWhiteSpace(display)) display = visualizer.VisualizerId;
                    DateTime vStamp;
                    try { vStamp = File.GetLastWriteTimeUtc(visualizer.Path); }
                    catch { vStamp = default; }
                    nextVisualizers[visualizer.Key] = new PixelVisualizerPackEntry
                    {
                        Key = visualizer.Key,
                        PluginId = record.Id,
                        PluginName = pluginName!,
                        VisualizerId = visualizer.VisualizerId,
                        DisplayName = display,
                        SpecPath = visualizer.Path,
                        Spec = visualizer.Spec,
                        PreviewPath = visualizer.PreviewPath,
                        Stamp = vStamp,
                    };
                }
            }
        }

        var facesChanged = !SameFaces(_faces, nextFaces);
        var visualizersChanged = !SameVisualizers(_visualizers, nextVisualizers);
        var stylesChanged = !SameCalendarStyles(_calendarStyles, nextStyles);
        var changed = !SameRecipes(_materials, next) || !SameSummaries(_summaries, summaries)
                      || facesChanged || visualizersChanged || stylesChanged
                      || !SameErrors(_errors, errors);
        _materials.Clear();
        foreach (var pair in next) _materials[pair.Key] = pair.Value;
        _faces.Clear();
        foreach (var pair in nextFaces) _faces[pair.Key] = pair.Value;
        _visualizers.Clear();
        foreach (var pair in nextVisualizers) _visualizers[pair.Key] = pair.Value;
        _calendarStyles.Clear();
        foreach (var pair in nextStyles) _calendarStyles[pair.Key] = pair.Value;
        _summaries.Clear();
        foreach (var pair in summaries) _summaries[pair.Key] = pair.Value;
        _visualizerCounts.Clear();
        foreach (var pair in visualizerCounts) _visualizerCounts[pair.Key] = pair.Value;
        _errors.Clear();
        foreach (var pair in errors) _errors[pair.Key] = pair.Value;
        if (facesChanged) FacesChanged?.Invoke();
        if (visualizersChanged) VisualizersChanged?.Invoke();
        if (stylesChanged) CalendarStylesChanged?.Invoke();
        if (nextFaces.Count > 0 || nextVisualizers.Count > 0 || nextStyles.Count > 0 || errors.Count > 0)
            DzTrace.Always($"[Appearance] refresh enabled={pluginsEnabled} " +
                           $"faces={nextFaces.Count} visualizers={nextVisualizers.Count} " +
                           $"calendarStyles={nextStyles.Count} errors={errors.Count}");
        return changed;
    }

    static bool SameCalendarStyles(Dictionary<string, CalendarStylePackEntry> a,
        Dictionary<string, CalendarStylePackEntry> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v)
            && v.SpecPath == p.Value.SpecPath && v.DisplayName == p.Value.DisplayName
            && v.Stamp == p.Value.Stamp);

    static bool SameRecipes(Dictionary<string, AcrylicHelper.GlassMaterialRecipe> a,
        Dictionary<string, AcrylicHelper.GlassMaterialRecipe> b)
        => a.Count == b.Count && a.All(p => b.ContainsKey(p.Key));

    static bool SameFaces(Dictionary<string, ClockFacePackEntry> a,
        Dictionary<string, ClockFacePackEntry> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v)
            && v.SpecPath == p.Value.SpecPath && v.DisplayName == p.Value.DisplayName
            && v.Stamp == p.Value.Stamp);

    static bool SameVisualizers(Dictionary<string, PixelVisualizerPackEntry> a,
        Dictionary<string, PixelVisualizerPackEntry> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v)
            && v.SpecPath == p.Value.SpecPath && v.DisplayName == p.Value.DisplayName
            && v.Stamp == p.Value.Stamp);

    static bool SameSummaries(Dictionary<string, (int, int, int)> a,
        Dictionary<string, (int, int, int)> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    static bool SameErrors(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    // ── 校验 ──

    public AppearancePackValidation Validate(string packageDir, PluginManifest manifest)
    {
        var result = new AppearancePackValidation();
        if (manifest.KindValue != PluginKind.Appearance)
        {
            result.Errors.Add("kind must be appearance");
            return result;
        }

        foreach (var relative in manifest.Payload?.Materials ?? new List<string>())
        {
            if (result.Errors.Count >= MaxReportedErrors) break;
            if (!PluginPaths.IsSafeRelativePath(relative))
            {
                result.Errors.Add($"materials path is unsafe: {relative}");
                continue;
            }
            if (!TryResolveFile(packageDir, relative, out var full, out var error))
            {
                result.Errors.Add(error!);
                continue;
            }
            var definitions = ReadMaterialFile(full, out error);
            if (definitions == null)
            {
                result.Errors.Add(error!);
                continue;
            }
            foreach (var definition in definitions)
            {
                if (result.Materials.Count >= MaxMaterials)
                {
                    result.Errors.Add($"too many materials (max {MaxMaterials})");
                    break;
                }
                ValidateMaterial(manifest, definition, result);
            }
        }

        foreach (var preset in manifest.Payload?.Presets ?? new List<PluginPresetDeclaration>())
        {
            if (result.Errors.Count >= MaxReportedErrors) break;
            if (result.Presets.Count >= MaxPresets)
            {
                result.Errors.Add($"too many presets (max {MaxPresets})");
                break;
            }
            if (!PluginPaths.IsSafeRelativePath(preset.File))
            {
                result.Errors.Add($"presets[].file is unsafe: {preset.File}");
                continue;
            }
            if (!TryResolveFile(packageDir, preset.File, out var full, out var error))
            {
                result.Errors.Add(error!);
                continue;
            }
            if (!TryMapPresetKind(preset.Kind, out var kind))
            {
                result.Errors.Add($"presets[].kind is not supported: {preset.Kind}");
                continue;
            }
            var validatedKind = kind;
            var record = PresetService.For(validatedKind).ValidateFile(full, out error);
            if (record == null && string.Equals(preset.Kind?.Trim(), "media", StringComparison.OrdinalIgnoreCase))
            {
                // media 同时覆盖「律动条/唱片机」两种预设，按文件里的 Kind 兜底。
                validatedKind = PresetKind.MediaPlayerVinyl;
                record = PresetService.For(validatedKind).ValidateFile(full, out error);
            }
            if (record == null)
            {
                result.Errors.Add($"preset '{preset.File}': {error}");
                continue;
            }
            result.Presets.Add(new AppearancePresetImport
            {
                Kind = validatedKind,
                Path = full,
                DeclaredKind = preset.Kind ?? ""
            });
        }

        foreach (var style in manifest.Payload?.CalendarStyles
                     ?? new List<PluginCalendarStyleDeclaration>())
        {
            if (result.Errors.Count >= MaxReportedErrors) break;
            if (style == null)
            {
                result.Errors.Add("calendarStyles[] entry must not be null");
                continue;
            }
            if (result.CalendarStyles.Count >= MaxCalendarStyles)
            {
                result.Errors.Add($"too many calendar styles (max {MaxCalendarStyles})");
                break;
            }
            if (!CalendarStyleSpecValidator.IsValidStyleId(style.Id))
            {
                result.Errors.Add($"calendarStyle id is invalid: '{style.Id}'");
                continue;
            }
            if (style.Name == null || !style.Name.HasAny)
            {
                result.Errors.Add($"calendarStyle '{style.Id}': name.zh/en is required");
                continue;
            }
            if (!PluginPaths.IsSafeRelativePath(style.File))
            {
                result.Errors.Add($"calendarStyle '{style.Id}': file is unsafe");
                continue;
            }
            if (!TryResolveFile(packageDir, style.File, out var styleFull, out var styleError))
            {
                result.Errors.Add($"calendarStyle '{style.Id}': {styleError}");
                continue;
            }
            if (!CalendarStyleSpecValidator.TryLoad(styleFull, out var spec, out styleError) || spec == null)
            {
                result.Errors.Add($"calendarStyle '{style.Id}': {styleError}");
                continue;
            }
            string? previewPath = null;
            if (!string.IsNullOrWhiteSpace(style.Preview))
            {
                if (!PluginPaths.IsSafeRelativePath(style.Preview))
                {
                    result.Errors.Add($"calendarStyle '{style.Id}': preview is unsafe");
                    continue;
                }
                if (!TryResolveFile(packageDir, style.Preview, out var stylePreview, out _))
                {
                    result.Errors.Add($"calendarStyle '{style.Id}': preview is missing");
                    continue;
                }
                previewPath = stylePreview;
            }
            result.CalendarStyles.Add(new AppearanceCalendarStyleImport
            {
                Key = $"pack:{manifest.Id}:{style.Id}",
                StyleId = style.Id,
                Name = style.Name,
                Path = styleFull,
                Spec = spec,
                PreviewPath = previewPath,
            });
        }

        foreach (var face in manifest.Payload?.Faces ?? new List<PluginFaceDeclaration>())
        {
            if (result.Errors.Count >= MaxReportedErrors) break;
            if (face == null)
            {
                result.Errors.Add("faces[] entry must not be null");
                continue;
            }
            if (result.Faces.Count >= MaxFaces)
            {
                result.Errors.Add($"too many faces (max {MaxFaces})");
                break;
            }
            if (!ClockFaceSpecValidator.IsValidFaceId(face.Id))
            {
                result.Errors.Add($"face id is invalid: '{face.Id}'");
                continue;
            }
            if (face.Name == null || !face.Name.HasAny)
            {
                result.Errors.Add($"face '{face.Id}': name.zh/en is required");
                continue;
            }
            if (!PluginPaths.IsSafeRelativePath(face.File))
            {
                result.Errors.Add($"face '{face.Id}': file is unsafe");
                continue;
            }
            if (!TryResolveFile(packageDir, face.File, out var full, out var error))
            {
                result.Errors.Add($"face '{face.Id}': {error}");
                continue;
            }
            if (!ClockFaceSpecValidator.TryLoad(full, out var spec, out error) || spec == null)
            {
                result.Errors.Add($"face '{face.Id}': {error}");
                continue;
            }
            string? preview = null;
            if (!string.IsNullOrWhiteSpace(face.Preview))
            {
                if (!PluginPaths.IsSafeRelativePath(face.Preview))
                {
                    result.Errors.Add($"face '{face.Id}': preview is unsafe");
                    continue;
                }
                if (TryResolveFile(packageDir, face.Preview!, out var previewFull, out _))
                    preview = previewFull;
            }
            var key = FaceKey(manifest.Id, face.Id);
            if (result.Faces.Any(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)))
            {
                result.Errors.Add($"face id is duplicated: {face.Id}");
                continue;
            }
            result.Faces.Add(new AppearanceFaceImport
            {
                Key = key,
                FaceId = face.Id,
                Name = face.Name,
                Path = full,
                Spec = spec,
                PreviewPath = preview,
            });
        }

        foreach (var visualizer in manifest.Payload?.Visualizers ?? new List<PluginVisualizerDeclaration>())
        {
            if (result.Errors.Count >= MaxReportedErrors) break;
            if (visualizer == null)
            {
                result.Errors.Add("visualizers[] entry must not be null");
                continue;
            }
            if (result.Visualizers.Count >= MaxVisualizers)
            {
                result.Errors.Add($"too many visualizers (max {MaxVisualizers})");
                break;
            }
            if (!PixelVisualizerSpecValidator.IsValidVisualizerId(visualizer.Id))
            {
                result.Errors.Add($"visualizer id is invalid: '{visualizer.Id}'");
                continue;
            }
            if (visualizer.Name == null || !visualizer.Name.HasAny)
            {
                result.Errors.Add($"visualizer '{visualizer.Id}': name.zh/en is required");
                continue;
            }
            if (!PluginPaths.IsSafeRelativePath(visualizer.File))
            {
                result.Errors.Add($"visualizer '{visualizer.Id}': file is unsafe");
                continue;
            }
            if (!TryResolveFile(packageDir, visualizer.File, out var visualizerFull, out var visualizerError))
            {
                result.Errors.Add($"visualizer '{visualizer.Id}': {visualizerError}");
                continue;
            }
            if (!PixelVisualizerSpecValidator.TryLoad(visualizerFull, out var visualizerSpec, out visualizerError)
                || visualizerSpec == null)
            {
                result.Errors.Add($"visualizer '{visualizer.Id}': {visualizerError}");
                continue;
            }
            string? visualizerPreview = null;
            if (!string.IsNullOrWhiteSpace(visualizer.Preview))
            {
                if (!PluginPaths.IsSafeRelativePath(visualizer.Preview))
                {
                    result.Errors.Add($"visualizer '{visualizer.Id}': preview is unsafe");
                    continue;
                }
                if (TryResolveFile(packageDir, visualizer.Preview!, out var visualizerPreviewFull, out _))
                    visualizerPreview = visualizerPreviewFull;
            }
            var visualizerKey = VisualizerKey(manifest.Id, visualizer.Id);
            if (result.Visualizers.Any(v => string.Equals(v.Key, visualizerKey, StringComparison.OrdinalIgnoreCase)))
            {
                result.Errors.Add($"visualizer id is duplicated: {visualizer.Id}");
                continue;
            }
            result.Visualizers.Add(new AppearanceVisualizerImport
            {
                Key = visualizerKey,
                VisualizerId = visualizer.Id,
                Name = visualizer.Name,
                Path = visualizerFull,
                Spec = visualizerSpec,
                PreviewPath = visualizerPreview,
            });
        }

        if (result.Ok && result.MaterialCount == 0 && result.PresetCount == 0 && result.FaceCount == 0
            && result.VisualizerCount == 0 && result.CalendarStyleCount == 0)
            result.Errors.Add("payload contains no materials, presets, faces, visualizers or calendar styles");
        return result;
    }

    void ValidateMaterial(PluginManifest manifest, AppearanceMaterialDefinition definition,
        AppearancePackValidation result)
    {
        if (!MaterialIdRe.IsMatch(definition.Id ?? ""))
        {
            result.Errors.Add($"material id is invalid: {definition.Id}");
            return;
        }
        if (!definition.Name.HasAny)
        {
            result.Errors.Add($"material '{definition.Id}': name.zh/en is required");
            return;
        }
        var backdrop = (definition.Backdrop ?? "").Trim().ToLowerInvariant();
        if (backdrop is not ("acrylic" or "blur"))
        {
            result.Errors.Add($"material '{definition.Id}': backdrop must be acrylic or blur");
            return;
        }
        if (definition.Blur is < 0 or > 60)
        {
            result.Errors.Add($"material '{definition.Id}': blur must be 0..60");
            return;
        }
        if (definition.Tint is < 0 or > 100)
        {
            result.Errors.Add($"material '{definition.Id}': tint must be 0..100");
            return;
        }
        if (definition.Luminosity is < 0 or > 150)
        {
            result.Errors.Add($"material '{definition.Id}': luminosity must be 0..150");
            return;
        }
        if (definition.Grain is < 0 or > 0.3)
        {
            result.Errors.Add($"material '{definition.Id}': grain must be 0..0.3");
            return;
        }
        var key = MaterialKey(manifest.Id, definition.Id ?? "");
        if (result.Materials.Any(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            result.Errors.Add($"material id is duplicated: {definition.Id}");
            return;
        }

        result.Materials.Add(new AcrylicHelper.GlassMaterialRecipe(
            key,
            "",
            backdrop == "blur" ? AcrylicHelper.AccentStateBlur : AcrylicHelper.AccentStateAcrylic,
            backdrop == "acrylic",
            definition.Blur,
            definition.Tint,
            definition.Luminosity,
            "Default",
            definition.Grain,
            definition.Name.Get("zh"),
            definition.Name.Get("en")));
    }

    static List<AppearanceMaterialDefinition>? ReadMaterialFile(string path, out string? error)
    {
        error = null;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                return JsonSerializer.Deserialize<List<AppearanceMaterialDefinition>>(text, JsonOptions);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var file = JsonSerializer.Deserialize<AppearanceMaterialFile>(text, JsonOptions);
                if (file?.Materials == null)
                {
                    error = "material file must contain materials[]";
                    return null;
                }
                return file.Materials;
            }
            error = "material file must be an array or an object with materials[]";
            return null;
        }
        catch (JsonException ex)
        {
            error = "material file is not valid JSON: " + ex.Message;
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    static bool TryResolveFile(string packageDir, string relative, out string full, out string? error)
    {
        full = "";
        error = null;
        var resolved = PluginPaths.ResolveInside(packageDir, relative);
        if (resolved == null)
        {
            error = $"unsafe path: {relative}";
            return false;
        }
        if (!File.Exists(resolved))
        {
            error = "file is missing: " + relative;
            return false;
        }
        if (new FileInfo(resolved).Length > MaxFileBytes)
        {
            error = "file is larger than 2 MB: " + relative;
            return false;
        }
        full = resolved;
        return true;
    }

    public static string MaterialKey(string pluginId, string materialId) => $"pack:{pluginId}:{materialId}";

    /// <summary>面盘 key：<c>pack:&lt;pluginId&gt;:&lt;faceId&gt;</c>，与材质同一命名口径。</summary>
    public static string FaceKey(string pluginId, string faceId) => $"pack:{pluginId}:{faceId}";

    public static string VisualizerKey(string pluginId, string visualizerId)
        => $"pack:{pluginId}:{visualizerId}";

#if DEBUG
    /// <summary>
    /// 自测用（<c>--ui-pixel</c>）：把目录里的 <c>*.json</c> 直接注册成某个假插件的样式，
    /// 绕过安装流程。只在 Debug 构建里编译，正式包永远走 <see cref="Refresh"/> 的校验。
    /// </summary>
    public void DebugRegisterVisualizers(string pluginId, string pluginName, string specDir)
    {
        if (!Directory.Exists(specDir)) return;
        foreach (var file in Directory.GetFiles(specDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!PixelVisualizerSpecValidator.IsValidVisualizerId(id)) continue;
            if (!PixelVisualizerSpecValidator.TryLoad(file, out var spec, out _) || spec == null) continue;
            var key = VisualizerKey(pluginId, id);
            _visualizers[key] = new PixelVisualizerPackEntry
            {
                Key = key,
                PluginId = pluginId,
                PluginName = pluginName,
                VisualizerId = id,
                DisplayName = id,
                SpecPath = file,
                Spec = spec,
                Stamp = File.GetLastWriteTimeUtc(file),
            };
        }
        VisualizersChanged?.Invoke();
    }
#endif

    public static bool IsPackMaterial(string? key)
        => !string.IsNullOrEmpty(key) && key.StartsWith("pack:", StringComparison.OrdinalIgnoreCase);

    static bool TryMapPresetKind(string? raw, out PresetKind kind)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "zone": kind = PresetKind.Zone; return true;
            case "panel": kind = PresetKind.Panel; return true;
            case "sticky": kind = PresetKind.StickyNote; return true;
            case "clock": kind = PresetKind.Clock; return true;
            case "calendar": kind = PresetKind.Calendar; return true;
            case "dock": kind = PresetKind.Dock; return true;
            case "media": kind = PresetKind.MediaPlayerBars; return true;
            default: kind = PresetKind.Zone; return false;
        }
    }

    // ── 安装 / 卸载 ──

    /// <summary>
    /// 导入预设（在包目录已落盘之后调用）。先清掉同包旧版本导入的预设，
    /// 任一条失败则回滚，避免留下半个包。
    /// </summary>
    public bool ImportPresets(string packageDir, PluginManifest manifest, out string? error)
    {
        error = null;
        if (manifest.KindValue != PluginKind.Appearance) return true;
        var validation = Validate(packageDir, manifest);
        if (!validation.Ok)
        {
            error = string.Join("; ", validation.Errors.Take(5));
            return false;
        }

        DeletePresets(manifest.Id);
        foreach (var preset in validation.Presets)
        {
            var imported = PresetService.For(preset.Kind)
                .ImportFile(preset.Path, manifest.Id, out var importError);
            if (imported != null) continue;
            DeletePresets(manifest.Id);
            error = $"cannot import preset '{Path.GetFileName(preset.Path)}': {importError}";
            return false;
        }
        foreach (var preset in validation.Presets)
        {
            DzTrace.Always($"[Appearance] imported preset {preset.Kind} from {manifest.Id}");
        }
        return true;
    }

    /// <summary>卸载/更新前清理：删除该包导入的全部预设。</summary>
    public void DeletePresets(string pluginId)
    {
        foreach (var kind in Enum.GetValues<PresetKind>())
        {
            try { PresetService.For(kind).DeleteForPack(pluginId); }
            catch (Exception ex) { DzTrace.Always($"[Appearance] cannot delete presets: {ex.Message}"); }
        }
    }

    /// <summary>记录被卸载后调用：撤销预设 + 材质 + 摘要。</summary>
    public void OnUninstalled(string pluginId)
    {
        DeletePresets(pluginId);
        foreach (var key in _materials.Keys
                     .Where(k => k.StartsWith(MaterialKey(pluginId, ""), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            _materials.Remove(key);
        _summaries.Remove(pluginId);
        _errors.Remove(pluginId);
        var facePrefix = FaceKey(pluginId, "");
        var removedFaces = _faces.Keys
            .Where(k => k.StartsWith(facePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var key in removedFaces) _faces.Remove(key);
        if (removedFaces.Count > 0) FacesChanged?.Invoke();
    }
}
