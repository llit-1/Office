using System.IO.Compression;
using System.Text;

namespace Office.Server.KnowledgeLibrary.ContentExtraction;

/// <summary>
/// Текст из .xlsx/.xlsm. Основной источник — xl/sharedStrings.xml: в нём и так лежит весь
/// уникальный текстовый пул книги (по всем листам сразу), отдельные sheetN.xml открывать не нужно.
/// Исключение — inline-строки (t="inlineStr"), которые в общий пул не попадают: для них
/// дополнительно проходим по листам.
/// </summary>
public static class XlsxTextExtractor
{
    public static async Task<string?> ExtractAsync(string fullPath, CancellationToken cancellationToken)
    {
        await using var fileStream = File.OpenRead(fullPath);
        using var archive = new ZipArchive(fileStream, ZipArchiveMode.Read, leaveOpen: false);
        cancellationToken.ThrowIfCancellationRequested();

        var output = new StringBuilder();

        // Файл читается по элементу и бросается, как только набран лимит текста для базы.
        bool Collect(ZipArchiveEntry entry, long maxBytes, string elementName)
        {
            foreach (var element in ZipXmlHelper.StreamElements(entry, maxBytes, elementName))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = string.Concat(ZipXmlHelper.TextOf(element, "t"));
                if (text.Length > 0) output.Append(text).Append(' ');
                if (output.Length > KnowledgeLibraryContentExtractor.MaxContentLength) return false;
            }
            return true;
        }

        var sharedStrings = ZipXmlHelper.EntriesMatching(archive, name =>
            string.Equals(name, "xl/sharedStrings.xml", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        var hasRoom = sharedStrings is null || Collect(sharedStrings, ZipXmlHelper.MaxSharedStringsBytes, "si");

        foreach (var entry in ZipXmlHelper.EntriesMatching(archive, name =>
                     name.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            if (!hasRoom) break;
            hasRoom = Collect(entry, ZipXmlHelper.MaxSheetBytes, "is");
        }

        var result = System.Text.RegularExpressions.Regex.Replace(output.ToString(), @"\s+", " ").Trim();
        return result.Length == 0 ? null : result;
    }
}
