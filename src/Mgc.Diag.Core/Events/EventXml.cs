using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Mgc.Diag.Events;

/// <summary>
/// Reads Windows events in their XML form: what EventRecord.ToXml() gives on the PC, and what
/// "wevtutil qe System /f:xml" or "/f:RenderedXml" writes (many &lt;Event&gt; elements, no root).
/// </summary>
public static class EventXml
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    /// <summary>One &lt;Event&gt; element; null when it is not a readable event.</summary>
    public static DiagEvent? Parse(string xml, string? message = null)
    {
        try
        {
            return FromElement(XElement.Parse(xml), message);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Every readable event in a wevtutil export. Unreadable ones are skipped.</summary>
    public static IEnumerable<DiagEvent> ParseMany(TextReader text)
    {
        var settings = new XmlReaderSettings
        {
            ConformanceLevel = ConformanceLevel.Fragment,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        using var reader = XmlReader.Create(text, settings);
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Event")
            {
                var element = (XElement)XNode.ReadFrom(reader);
                var e = FromElement(element, null);
                if (e is not null)
                {
                    yield return e;
                }
            }
            else
            {
                reader.Read();
            }
        }
    }

    private static DiagEvent? FromElement(XElement root, string? message)
    {
        var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : Ns;
        var system = root.Element(ns + "System");
        if (system is null)
        {
            return null;
        }
        var providerEl = system.Element(ns + "Provider");
        var provider = (string?)providerEl?.Attribute("Name") ?? (string?)providerEl?.Attribute("EventSourceName") ?? "";
        if (!int.TryParse(system.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }
        var time = (string?)system.Element(ns + "TimeCreated")?.Attribute("SystemTime");
        if (!DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
        {
            return null;
        }
        _ = int.TryParse(system.Element(ns + "Level")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var levelNumber);
        var level = levelNumber is >= 1 and <= 3 ? (EventLevel)levelNumber : EventLevel.Information;

        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        var eventData = root.Element(ns + "EventData");
        if (eventData is not null)
        {
            foreach (var d in eventData.Elements(ns + "Data"))
            {
                values.Add(d.Value);
                var name = (string?)d.Attribute("Name");
                if (!string.IsNullOrEmpty(name))
                {
                    data[name] = d.Value;
                }
            }
        }
        else if (root.Element(ns + "UserData")?.Elements().FirstOrDefault() is { } user)
        {
            foreach (var d in user.Elements())
            {
                values.Add(d.Value);
                data[d.Name.LocalName] = d.Value;
            }
        }

        message ??= root.Element(ns + "RenderingInfo")?.Element(ns + "Message")?.Value ?? "";
        return new DiagEvent(
            Log: system.Element(ns + "Channel")?.Value ?? "",
            Provider: provider,
            EventId: id,
            Level: level,
            Time: when.ToUniversalTime(),
            Computer: system.Element(ns + "Computer")?.Value ?? "",
            Message: message.Trim(),
            Data: data,
            Values: values);
    }
}
