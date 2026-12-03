using System.Text.RegularExpressions;

namespace JobFlow.Application;

public static class CoverLetterName
{
    public const string RussianNameQuestion = "Имя и фамилия для русскоязычного сопроводительного письма";

    private static readonly Regex RussianWording = new(
        @"(?<!\p{L})(здравствуйте|добрый день|с уважением|рассматриваю вакансию|буду рад|мой опыт|вашей команде)(?!\p{L})",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Localize(string letter, string profileName, string russianName)
    {
        if (string.IsNullOrWhiteSpace(profileName) || string.IsNullOrWhiteSpace(russianName) ||
            !RussianWording.IsMatch(letter) ||
            letter.Count(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё') <=
            letter.Count(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z'))
            return letter;

        var name = string.Join(@"[^\S\r\n]+", profileName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(Regex.Escape));
        return Regex.Replace(letter, $@"(?<![\p{{L}}\p{{N}}_]){name}(?![\p{{L}}\p{{N}}_])", _ => russianName,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
