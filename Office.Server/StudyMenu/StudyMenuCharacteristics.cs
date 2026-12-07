using System.Text.Json;

namespace Office.Server.StudyMenu;

public sealed record StudyMenuCharacteristicDto(string Title, string Value);

public static class StudyMenuCharacteristics
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Serialize(IEnumerable<StudyMenuCharacteristicDto> characteristics) =>
        JsonSerializer.Serialize(
            characteristics
                .Select(x => new StudyMenuCharacteristicDto(x.Title.Trim(), x.Value.Trim()))
                .Where(x => x.Title.Length > 0 || x.Value.Length > 0)
                .ToList(),
            JsonOptions);

    public static IReadOnlyList<StudyMenuCharacteristicDto> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<StudyMenuCharacteristicDto>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
