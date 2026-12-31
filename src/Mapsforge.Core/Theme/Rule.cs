using Mapsforge.Core.MapData;

namespace Mapsforge.Core.Theme;

public enum ElementKind { Any, Node, Way }

/// <summary>Read-only view of the attributes of a node or way, as seen by theme rules.</summary>
internal readonly struct ElementView
{
    public ElementKind Kind { get; init; }
    public Tag[] Tags { get; init; }
    public string? Name { get; init; }
    public string? Ref { get; init; }
    public string? HouseNumber { get; init; }
    public bool Closed { get; init; }

    public string? Get(string key)
    {
        foreach (var tag in Tags)
            if (tag.Key == key)
                return tag.Value;
        return key switch
        {
            "name" => Name,
            "ref" => Ref,
            "addr:housenumber" => HouseNumber,
            _ => null,
        };
    }
}

/// <summary>A theme rule (<c>&lt;m&gt;</c> element): conditions plus instructions and nested rules.</summary>
internal sealed class Rule
{
    public ElementKind Element { get; init; }
    public string[]? Keys { get; init; }
    public string[]? Values { get; init; }
    public bool? Closed { get; init; }
    public int ZoomMin { get; init; }
    public int ZoomMax { get; init; } = int.MaxValue;
    public bool SelectFirst { get; init; }
    public List<RenderInstruction> Instructions { get; } = [];
    public List<Rule> Children { get; } = [];

    public bool Matches(in ElementView element, int zoom)
    {
        if (zoom < ZoomMin || zoom > ZoomMax)
            return false;
        if (Element != ElementKind.Any && element.Kind != Element)
            return false;
        if (Closed is { } closed && closed != element.Closed)
            return false;
        if (Keys == null)
            return true;

        foreach (var key in Keys)
        {
            var value = element.Get(key);
            if (Values == null)
            {
                if (value != null)
                    return true;
            }
            else if (value == null ? Array.IndexOf(Values, "~") >= 0 : Array.IndexOf(Values, value) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Collects the instructions of this rule and its matching descendants. Returns false when the rule itself does not match.</summary>
    public bool Collect(in ElementView element, int zoom, List<RenderInstruction> output)
    {
        if (!Matches(element, zoom))
            return false;

        output.AddRange(Instructions);
        foreach (var child in Children)
            if (child.Collect(element, zoom, output) && SelectFirst)
                break;
        return true;
    }
}
