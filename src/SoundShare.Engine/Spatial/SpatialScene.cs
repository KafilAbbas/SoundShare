using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace SoundShare.Engine.Spatial;

public sealed record SpatialSceneDocument(
    string Name,
    int SampleRate,
    IReadOnlyList<SpatialObjectState> Objects)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly XNamespace AdmNs = "urn:ebu:metadata-schema:ebuCore_2016";

    public static SpatialSceneDocument CreateDefault() => new(
        "SoundShare 3D Demo",
        48000,
        [
            new SpatialObjectState("obj-1", "Lead Voice", 0.0f, 0.85f, 0.0f, 0.9f, 0.1f),
            new SpatialObjectState("obj-2", "Overhead Pad", -0.55f, 0.35f, 0.78f, 0.65f, 0.4f),
            new SpatialObjectState("obj-3", "Rear FX", 0.70f, -0.65f, 0.15f, 0.70f, 0.2f)
        ]);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static bool TryFromJson(string json, out SpatialSceneDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<SpatialSceneDocument>(json, JsonOptions);
            if (parsed is null || parsed.Objects is null)
            {
                return false;
            }

            var safe = parsed.Objects
                .Take(SpatialObjectState.MaxObjects)
                .Select(o => o.Clamped())
                .ToList();

            document = new SpatialSceneDocument(
                string.IsNullOrWhiteSpace(parsed.Name) ? "Imported Scene" : parsed.Name.Trim(),
                parsed.SampleRate > 0 ? parsed.SampleRate : 48000,
                safe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Exports scene objects as an open ITU-R BS.2076 ADM-compatible XML metadata document.
    /// </summary>
    public string ToAdmXml()
    {
        var objectsElement = new XElement(AdmNs + "audioObjects");
        var formatsElement = new XElement(AdmNs + "audioFormats");

        foreach (var raw in Objects.Take(SpatialObjectState.MaxObjects))
        {
            var obj = raw.Clamped();
            var blockId = $"AB_{obj.Id}";
            var chId = $"AC_{obj.Id}";

            objectsElement.Add(new XElement(
                AdmNs + "audioObject",
                new XAttribute("audioObjectID", obj.Id),
                new XAttribute("audioObjectName", obj.Name),
                new XAttribute("gain", Fmt(obj.Gain)),
                new XAttribute("mute", obj.Muted ? "1" : "0"),
                new XElement(AdmNs + "audioChannelFormatIDRef", chId)));

            formatsElement.Add(new XElement(
                AdmNs + "audioChannelFormat",
                new XAttribute("audioChannelFormatID", chId),
                new XAttribute("audioChannelFormatName", obj.Name),
                new XAttribute("typeLabel", "0003"),
                new XAttribute("typeDefinition", "Objects"),
                new XElement(
                    AdmNs + "audioBlockFormat",
                    new XAttribute("audioBlockFormatID", blockId),
                    new XElement(AdmNs + "cartesian", "1"),
                    new XElement(AdmNs + "position", new XAttribute("coordinate", "X"), Fmt(obj.X)),
                    new XElement(AdmNs + "position", new XAttribute("coordinate", "Y"), Fmt(obj.Y)),
                    new XElement(AdmNs + "position", new XAttribute("coordinate", "Z"), Fmt(obj.Z)),
                    new XElement(AdmNs + "width", Fmt(obj.Size)),
                    new XElement(AdmNs + "gain", Fmt(obj.Gain)))));
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(
                AdmNs + "ebuCoreMain",
                new XElement(
                    AdmNs + "audioFormatExtended",
                    new XAttribute("sceneName", Name),
                    new XAttribute("sampleRate", SampleRate),
                    objectsElement,
                    formatsElement)));

        return doc.ToString();
    }

    /// <summary>
    /// Parses an ADM XML metadata document produced by <see cref="ToAdmXml"/> or compatible tools.
    /// </summary>
    public static bool TryFromAdmXml(string xml, out SpatialSceneDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(xml))
        {
            return false;
        }

        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var ext = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "audioFormatExtended");
            if (ext is null)
            {
                return false;
            }

            var sceneName = (string?)ext.Attribute("sceneName") ?? "ADM Scene";
            var sampleRate = int.TryParse((string?)ext.Attribute("sampleRate"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sr) && sr > 0
                ? sr
                : 48000;

            var blocksByChannel = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var cf in ext.Descendants().Where(e => e.Name.LocalName == "audioChannelFormat"))
            {
                var chId = (string?)cf.Attribute("audioChannelFormatID");
                var block = cf.Descendants().FirstOrDefault(e => e.Name.LocalName == "audioBlockFormat");
                if (!string.IsNullOrWhiteSpace(chId) && block is not null)
                {
                    blocksByChannel[chId] = block;
                }
            }

            var results = new List<SpatialObjectState>();
            foreach (var ao in ext.Descendants().Where(e => e.Name.LocalName == "audioObject"))
            {
                if (results.Count >= SpatialObjectState.MaxObjects)
                {
                    break;
                }

                var id = (string?)ao.Attribute("audioObjectID") ?? $"obj-{results.Count + 1}";
                var name = (string?)ao.Attribute("audioObjectName") ?? id;
                var muted = (string?)ao.Attribute("mute") is "1" or "true";
                var gain = ParseFloat((string?)ao.Attribute("gain"), 1f);

                float x = 0f, y = 1f, z = 0f, size = 0f;
                var chRef = (string?)ao.Elements().FirstOrDefault(e => e.Name.LocalName == "audioChannelFormatIDRef");
                if (chRef is not null && blocksByChannel.TryGetValue(chRef, out var block))
                {
                    foreach (var pos in block.Elements().Where(e => e.Name.LocalName == "position"))
                    {
                        var coord = (string?)pos.Attribute("coordinate");
                        var val = ParseFloat(pos.Value, 0f);
                        switch (coord?.ToUpperInvariant())
                        {
                            case "X": x = val; break;
                            case "Y": y = val; break;
                            case "Z": z = val; break;
                        }
                    }

                    size = ParseFloat(block.Elements().FirstOrDefault(e => e.Name.LocalName == "width")?.Value, 0f);
                    var blockGain = block.Elements().FirstOrDefault(e => e.Name.LocalName == "gain")?.Value;
                    if (blockGain is not null)
                    {
                        gain = ParseFloat(blockGain, gain);
                    }
                }

                results.Add(new SpatialObjectState(id, name, x, y, z, gain, size, muted).Clamped());
            }

            document = new SpatialSceneDocument(sceneName, sampleRate, results);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Fmt(float value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static float ParseFloat(string? text, float fallback) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed)
            ? parsed
            : fallback;
}
