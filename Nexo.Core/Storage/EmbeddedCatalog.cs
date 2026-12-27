using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace Nexo.Core.Storage;

internal static class EmbeddedCatalog
{
    internal static T Read<T>(Assembly assembly, string name, Func<Stream, T> parse)
    {
        using var source = assembly.GetManifestResourceStream("Nexo.Catalog.zip")
            ?? throw new InvalidDataException("Missing embedded text catalog.");
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        var entry = archive.GetEntry(name) ?? throw new FileNotFoundException("Missing embedded text resource.", name);
        using var file = entry.Open();
        return parse(file);
    }

    internal static T Json<T>(Assembly assembly, string name) =>
        Read(assembly, name, stream => JsonSerializer.Deserialize<T>(stream)
            ?? throw new JsonException("Invalid embedded text catalog."));
}
