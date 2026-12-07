namespace Office.Server.StudyMenu;

/// <summary>
/// Фото отдаются без входа, поэтому тип определяется по первым байтам, а не по имени файла:
/// SVG или HTML под видом картинки не пройдут.
/// </summary>
public static class StudyMenuImagePolicy
{
    public const int MaxBytes = 3 * 1024 * 1024;

    public static string? DetectContentType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return "image/webp";
        return null;
    }
}
