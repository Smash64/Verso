using System.IO.Compression;

namespace Verso.Core;

public static partial class EpubService
{
    public static byte[]? ReadCover(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entries = GetEntries(archive);
        var package = ReadPackage(entries);
        var coverId = (string?)package.Metadata.Elements().FirstOrDefault(item =>
            item.Name.LocalName == "meta" && (string?)item.Attribute("name") == "cover")?.Attribute("content");
        var item = package.Items.Values.FirstOrDefault(node => HasToken((string?)node.Attribute("properties"), "cover-image")) ??
            package.Items.GetValueOrDefault(coverId ?? "");
        var coverPath = ResolvePath(package.Path, (string?)item?.Attribute("href"));
        if (coverPath is null)
        {
            var reference = package.Root.Elements().FirstOrDefault(node => node.Name.LocalName == "guide")?
                .Elements().FirstOrDefault(node => HasToken((string?)node.Attribute("type"), "cover"));
            coverPath = ResolvePath(package.Path, (string?)reference?.Attribute("href"));
        }
        if (coverPath is null || !entries.TryGetValue(coverPath, out var cover)) return null;
        if (Path.GetExtension(coverPath).ToLowerInvariant() is ".html" or ".xhtml" or ".htm")
        {
            var image = ReadXml(cover).Descendants().FirstOrDefault(node => node.Name.LocalName is "img" or "image");
            var source = image?.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName is "src" or "href")?.Value;
            var imagePath = ResolvePath(coverPath, source);
            if (imagePath is null || !entries.TryGetValue(imagePath, out cover)) return null;
            coverPath = imagePath;
        }
        if (Path.GetExtension(coverPath).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp") ||
            cover.Length is < 1 or > 8 * 1024 * 1024) return null;
        using var stream = cover.Open();
        using var bytes = new MemoryStream((int)cover.Length);
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
