using System.Text;

namespace Office.Server.KnowledgeLibrary;

/// <summary>
/// Ключ для сравнения названия юрлица с названием папки в «Справочных документах».
/// В справочнике юрлица пишут с кавычками разных видов и точками, а папки создают без них,
/// поэтому сравниваются только буквы и цифры: без регистра, ё приравнена к е.
/// </summary>
public static class KnowledgeLibraryAccessName
{
    public static string Key(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var symbol in value)
        {
            if (!char.IsLetterOrDigit(symbol))
                continue;

            var upper = char.ToUpperInvariant(symbol);
            builder.Append(upper == 'Ё' ? 'Е' : upper);
        }

        return builder.ToString();
    }
}
