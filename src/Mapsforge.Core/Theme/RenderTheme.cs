using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Mapsforge.Core.MapData;

namespace Mapsforge.Core.Theme;

/// <summary>
/// A Mapsforge / VTM render theme (XML). Parsing is restricted to the style layer selected at load time,
/// so instructions of inactive categories are dropped up front. Rule evaluation results are cached per tag combination and zoom.
/// </summary>
public sealed class RenderTheme
{
    private readonly List<Rule> _rules = [];
    private readonly Dictionary<string, OutlineStyle> _outlines = [];
    private readonly Dictionary<string, SymbolInstruction> _symbolStyles = [];
    private readonly ConcurrentDictionary<MatchKey, RenderInstruction[]> _cache = new();
    private int _order;

    private readonly record struct MatchKey(ElementKind Kind, bool Closed, bool HasName, int Zoom, string TagKey);

    private RenderTheme(string baseDirectory) => BaseDirectory = baseDirectory;

    public string BaseDirectory { get; }
    public uint MapBackground { get; private set; } = 0xFFFFFFFF;
    public IReadOnlyList<StyleLayer> StyleLayers { get; private set; } = [];
    public string? SelectedStyleLayer { get; private set; }

    public static RenderTheme Load(string path, string? styleLayerId = null)
    {
        var doc = XDocument.Load(path);
        var root = doc.Root ?? throw new InvalidDataException("Empty render theme.");
        var theme = new RenderTheme(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
        theme.Parse(root, styleLayerId);
        return theme;
    }

    public OutlineStyle? GetOutline(string id) => _outlines.GetValueOrDefault(id);

    public IReadOnlyList<RenderInstruction> MatchPoi(Poi poi, int zoom) =>
        Match(new ElementView { Kind = ElementKind.Node, Tags = poi.Tags, Name = poi.Name, HouseNumber = poi.HouseNumber },
            poi.TagKey, zoom);

    public IReadOnlyList<RenderInstruction> MatchWay(Way way, int zoom) =>
        Match(new ElementView { Kind = ElementKind.Way, Tags = way.Tags, Name = way.Name, Ref = way.Ref, HouseNumber = way.HouseNumber, Closed = way.IsClosed },
            way.TagKey, zoom);

    private RenderInstruction[] Match(in ElementView element, string tagKey, int zoom)
    {
        var key = new MatchKey(element.Kind, element.Closed, element.Name != null, zoom, tagKey);
        if (_cache.TryGetValue(key, out var cached))
            return cached;

        var output = new List<RenderInstruction>();
        foreach (var rule in _rules)
            rule.Collect(element, zoom, output);
        var result = output.ToArray();
        _cache[key] = result;
        return result;
    }

    // ---- parsing ---------------------------------------------------------------------------------------------

    private void Parse(XElement root, string? styleLayerId)
    {
        if (root.Attribute("map-background") is { } bg)
            MapBackground = ParseColor(bg.Value);

        HashSet<string>? categories = null;
        if (root.Elements().FirstOrDefault(e => e.Name.LocalName == "stylemenu") is { } menu)
            categories = ParseStyleMenu(menu, styleLayerId);

        foreach (var element in root.Descendants().Where(e => e.Name.LocalName == "outline-layer"))
        {
            if (element.Attribute("id") is { } id && InCategory(element, categories))
                _outlines[id.Value] = new OutlineStyle(ParseColor(Attr(element, "stroke", "#000000")), Float(element, "width", 1));
        }

        foreach (var element in root.Elements().Where(e => e.Name.LocalName == "style-symbol"))
        {
            if (element.Attribute("id") is { } id)
                _symbolStyles[id.Value] = new SymbolInstruction { Path = Attr(element, "src", ""), Width = Float(element, "symbol-width", 0), Height = Float(element, "symbol-height", 0) };
        }

        foreach (var element in root.Elements().Where(e => e.Name.LocalName == "m"))
            if (ParseRule(element, categories, ElementKind.Any, null) is { } rule)
                _rules.Add(rule);
    }

    private HashSet<string> ParseStyleMenu(XElement menu, string? requested)
    {
        var layers = new List<StyleLayer>();
        var cats = new Dictionary<string, List<string>>();
        var overlays = new Dictionary<string, List<string>>();
        var enabled = new HashSet<string>();
        foreach (var layer in menu.Elements().Where(e => e.Name.LocalName == "layer"))
        {
            var id = Attr(layer, "id", "");
            var name = layer.Elements().Where(e => e.Name.LocalName == "name").Select(e => Attr(e, "value", "")).FirstOrDefault(n => n != "") ?? id;
            layers.Add(new StyleLayer(id, name, Attr(menu, "defaultvalue", "") == id));
            cats[id] = layer.Elements().Where(e => e.Name.LocalName == "cat").Select(e => Attr(e, "id", "")).ToList();
            overlays[id] = layer.Elements().Where(e => e.Name.LocalName == "overlay").Select(e => Attr(e, "id", "")).ToList();
            if (Attr(layer, "enabled", "false") == "true")
                enabled.Add(id);
        }

        StyleLayers = layers;
        var selected = requested != null && cats.ContainsKey(requested) ? requested
            : layers.FirstOrDefault(l => l.IsDefault)?.Id ?? layers.FirstOrDefault()?.Id;
        SelectedStyleLayer = selected;

        var active = new HashSet<string>();
        if (selected != null)
        {
            active.UnionWith(cats[selected]);
            foreach (var overlay in overlays[selected].Where(enabled.Contains))
                active.UnionWith(cats[overlay]);
        }
        return active;
    }

    private static bool InCategory(XElement element, HashSet<string>? categories) =>
        categories == null || element.Attribute("cat") is not { } cat || categories.Contains(cat.Value);

    private Rule? ParseRule(XElement element, HashSet<string>? categories, ElementKind parentKind, string[]? parentKeys)
    {
        if (!InCategory(element, categories))
            return null;

        var kind = Attr(element, "e", "any") switch { "node" => ElementKind.Node, "way" => ElementKind.Way, _ => ElementKind.Any };
        var keyAttr = element.Attribute("k")?.Value;
        var keys = keyAttr is null or "*" ? null : keyAttr.Split('|');
        var valueAttr = element.Attribute("v")?.Value;
        var values = valueAttr is null or "*" ? null : valueAttr.Split('|');
        // a nested rule that only constrains the value refers to the key of its parent
        if (keys == null && keyAttr == null && values != null)
            keys = parentKeys;

        var rule = new Rule
        {
            Element = kind,
            Keys = keys,
            Values = values,
            Closed = Attr(element, "closed", "any") switch { "yes" => true, "no" => false, _ => null },
            ZoomMin = (int)Float(element, "zoom-min", 0),
            ZoomMax = element.Attribute("zoom-max") is { } zmax ? (int)ParseFloat(zmax.Value) : int.MaxValue,
            SelectFirst = Attr(element, "select", "") == "first",
        };

        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName == "m")
            {
                if (ParseRule(child, categories, kind, keys) is { } sub)
                    rule.Children.Add(sub);
            }
            else if (InCategory(child, categories) && ParseInstruction(child) is { } instruction)
            {
                instruction.Order = _order++;
                rule.Instructions.Add(instruction);
            }
        }
        return rule;
    }

    private RenderInstruction? ParseInstruction(XElement e)
    {
        switch (e.Name.LocalName)
        {
            case "line":
                return new LineInstruction
                {
                    Stroke = ParseColor(Attr(e, "stroke", "#000000")),
                    Width = Float(e, "width", 1),
                    DashArray = e.Attribute("dasharray") is { } dash ? dash.Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseFloat).ToArray() : null,
                    Cap = Attr(e, "cap", "round") switch { "butt" => StrokeCap.Butt, "square" => StrokeCap.Square, _ => StrokeCap.Round },
                    OutlineId = e.Attribute("outline")?.Value,
                    IsFixedWidth = Attr(e, "fix", "false") == "true",
                };
            case "area":
                return new AreaInstruction
                {
                    HasFill = e.Attribute("fill") != null,
                    Fill = ParseColor(Attr(e, "fill", "#00000000")),
                    Stroke = ParseColor(Attr(e, "stroke", "#00000000")),
                    StrokeWidth = Float(e, "stroke-width", 0),
                };
            case "caption":
                var style = Attr(e, "style", "normal");
                return new CaptionInstruction
                {
                    Key = Attr(e, "k", "name"),
                    Style = (style.Contains("bold") ? FontStyle.Bold : 0) | (style.Contains("italic") ? FontStyle.Italic : 0),
                    Size = Float(e, "size", 10),
                    Priority = (int)Float(e, "priority", 0),
                    Fill = ParseColor(Attr(e, "fill", "#000000")),
                    Stroke = ParseColor(Attr(e, "stroke", "#FFFFFF")),
                    StrokeWidth = Float(e, "stroke-width", 0),
                    Dy = Float(e, "dy", 0),
                };
            case "circle":
                return new CircleInstruction
                {
                    Radius = Float(e, "radius", 5),
                    Fill = ParseColor(Attr(e, "fill", "#00000000")),
                    Stroke = ParseColor(Attr(e, "stroke", "#00000000")),
                    StrokeWidth = Float(e, "stroke-width", 0),
                };
            case "symbol":
                var template = e.Attribute("use") is { } use && _symbolStyles.TryGetValue(use.Value, out var s) ? s : null;
                return new SymbolInstruction
                {
                    Path = e.Attribute("src")?.Value ?? template?.Path ?? "",
                    Width = e.Attribute("symbol-width") != null ? Float(e, "symbol-width", 0) : template?.Width ?? 0,
                    Height = e.Attribute("symbol-height") != null ? Float(e, "symbol-height", 0) : template?.Height ?? 0,
                    Priority = (int)Float(e, "priority", 0),
                };
            case "lineSymbol":
                return new LineSymbolInstruction
                {
                    Path = Attr(e, "src", ""),
                    Width = Float(e, "symbol-width", 0),
                    Height = Float(e, "symbol-height", 0),
                    Repeat = Attr(e, "repeat", "false") == "true",
                    Gap = Float(e, "repeat-gap", 200),
                    Start = Float(e, "repeat-start", 30),
                    Rotate = Attr(e, "rotate", "true") != "false",
                };
            default:
                return null;
        }
    }

    private static string Attr(XElement e, string name, string fallback) => e.Attribute(name)?.Value ?? fallback;

    private static float Float(XElement e, string name, float fallback) =>
        e.Attribute(name) is { } a ? ParseFloat(a.Value) : fallback;

    private static float ParseFloat(string text) => float.Parse(text.Trim(), CultureInfo.InvariantCulture);

    /// <summary>Parses #RGB, #RRGGBB or #AARRGGBB into 0xAARRGGBB.</summary>
    public static uint ParseColor(string text)
    {
        var hex = text.Trim().TrimStart('#');
        if (hex.Length == 3)
            hex = string.Concat(hex.Select(c => new string(c, 2)));
        var value = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return hex.Length <= 6 ? 0xFF000000 | value : value;
    }
}
