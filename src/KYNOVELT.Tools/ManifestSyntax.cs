using System.Text.Json;
using System.Xml;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal static class ManifestSyntax
{
    internal static void RequireSupported(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".json" or ".csproj" or ".props" or ".targets"))
            throw new RejectedRequest("Choose a .json, .csproj, .props or .targets file.");
    }

    internal static string Check(string path, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            try { using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 }); }
            catch (JsonException ex) { throw new RejectedRequest($"Invalid JSON at line {1 + ex.LineNumber}, byte {1 + ex.BytePositionInLine}."); }
            return "JSON syntax verified.";
        }
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = EntryContent.MaxTextFile };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), settings);
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "Project")
                throw new RejectedRequest("Expected an MSBuild Project root element.");
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (reader.Depth > 64) throw new RejectedRequest("Project XML exceeds the supported depth.");
            }
        }
        catch (XmlException ex) { throw new RejectedRequest($"Invalid or unsupported project XML at line {ex.LineNumber}, column {ex.LinePosition}."); }
        return "MSBuild XML syntax and Project root verified.";
    }
}
