using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Office.Server.KnowledgeLibrary.ContentExtraction;

/// <summary>
/// Общий помощник для форматов "zip с XML внутри" (docx/xlsx/pptx — OOXML, odt/ods/odp —
/// OpenDocument). Специально не тянем DocumentFormat.OpenXml/ClosedXML — для извлечения текста
/// (не рендера) хватает System.IO.Compression + System.Xml.Linq из BCL, без новых NuGet-зависимостей.
/// Совпадения элементов — по LocalName, без привязки к конкретному namespace-префиксу: разные
/// генераторы документов иногда используют нестандартные префиксы для одних и тех же namespace'ов.
/// </summary>
public static class ZipXmlHelper
{
    // Размер архива ничего не говорит о распакованном: XML сжимается в тысячу раз, а дерево в памяти
    // ещё в разы больше текста. Поэтому считаются реально распакованные байты, а не заявленные в архиве.
    private const long MaxDocumentBytes = 32L * 1024 * 1024;
    private const long MaxElementBytes = 16L * 1024 * 1024;
    private const int MaxDepth = 256;

    public const long MaxSharedStringsBytes = 100L * 1024 * 1024;
    public const long MaxSheetBytes = 512L * 1024 * 1024;

    private static readonly XmlReaderSettings ReaderSettings = new() { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true };

    public static XDocument? ReadEntryAsXml(ZipArchive archive, string entryName)
    {
        var entry = archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, entryName, StringComparison.OrdinalIgnoreCase));
        return entry is null ? null : ReadAsXml(entry);
    }

    public static XDocument ReadAsXml(ZipArchiveEntry entry)
    {
        using var stream = new LimitedStream(entry.Open(), MaxDocumentBytes, MaxDocumentBytes);
        using var reader = XmlReader.Create(stream, ReaderSettings);
        var document = XDocument.Load(reader);
        EnsureDepth(document.Root);
        return document;
    }

    /// <summary>
    /// Элементы с данными именами по одному, без загрузки всего файла в память.
    /// Вложенные в уже отданный элемент отдельно не приходят.
    /// </summary>
    public static IEnumerable<XElement> StreamElements(ZipArchiveEntry entry, long maxBytes, params string[] localNames)
    {
        using var stream = new LimitedStream(entry.Open(), maxBytes, MaxElementBytes);
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (reader.Read())
        {
            // Предел на один элемент: между элементами память не копится.
            stream.ResetWindow();
            if (reader.NodeType != XmlNodeType.Element || !localNames.Contains(reader.LocalName))
                continue;

            XElement element;
            using (var subtree = reader.ReadSubtree())
                element = XElement.Load(subtree);
            EnsureDepth(element);
            yield return element;
        }
    }

    /// <summary>Текст вложенных элементов собирается на каждом уровне, и глубокая вложенность множит его объём.</summary>
    private static void EnsureDepth(XElement? root)
    {
        var depth = 0;
        XNode? node = root;
        while (node is not null)
        {
            if (node is XElement { FirstNode: { } child })
            {
                if (++depth > MaxDepth)
                    throw new ZipContentTooLargeException();
                node = child;
                continue;
            }

            while (node != root && node!.NextNode is null)
            {
                node = node.Parent;
                depth--;
            }
            node = node == root ? null : node!.NextNode;
        }
    }

    public static IEnumerable<ZipArchiveEntry> EntriesMatching(ZipArchive archive, Func<string, bool> predicate) =>
        archive.Entries.Where(e => predicate(e.FullName));

    /// <summary>Текст всех элементов с данным LocalName, в порядке документа.</summary>
    public static IEnumerable<string> TextOf(XElement root, string localName) =>
        root.Descendants().Where(e => e.Name.LocalName == localName).Select(e => e.Value);
}

/// <summary>Содержимое архива после распаковки больше допустимого.</summary>
public sealed class ZipContentTooLargeException() : Exception("Содержимое файла слишком большое.");

/// <summary>Поток только для чтения, который обрывается на лимите: общем и на текущее окно.</summary>
internal sealed class LimitedStream(Stream inner, long maxTotal, long maxWindow) : Stream
{
    private long _total;
    private long _window;

    public void ResetWindow() => _window = 0;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        _total += read;
        _window += read;
        if (_total > maxTotal || _window > maxWindow)
            throw new ZipContentTooLargeException();
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
