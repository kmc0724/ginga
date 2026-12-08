using System.Text;

namespace Ginga;

internal static class HangulComposition
{
    private const string Initials = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";
    private const string Vowels = "ㅏㅐㅑㅒㅓㅔㅕㅖㅗㅘㅙㅚㅛㅜㅝㅞㅟㅠㅡㅢㅣ";
    private const string Finals = " ㄱㄲㄳㄴㄵㄶㄷㄹㄺㄻㄼㄽㄾㄿㅀㅁㅂㅄㅅㅆㅇㅈㅊㅋㅌㅍㅎ";

    internal static bool IsJamo(char character) =>
        Initials.Contains(character) || Vowels.Contains(character) ||
        (character != ' ' && Finals.Contains(character));

    internal static string Compose(string keys)
    {
        var result = new StringBuilder();
        int i = 0;
        while (i < keys.Length)
        {
            char first = keys[i++];
            int initial = Initials.IndexOf(first);
            if (initial < 0 || i == keys.Length || !Vowels.Contains(keys[i]))
            {
                result.Append(first);
                continue;
            }

            char vowel = keys[i++];
            if (i < keys.Length && CombineVowels(vowel, keys[i]) is char combinedVowel)
            {
                vowel = combinedVowel;
                i++;
            }

            int final = 0;
            if (i < keys.Length && Finals.IndexOf(keys[i]) > 0 && !HasVowelAt(i + 1))
            {
                char trailing = keys[i++];
                if (i < keys.Length && !HasVowelAt(i + 1) && CombineFinals(trailing, keys[i]) is char combinedFinal)
                {
                    trailing = combinedFinal;
                    i++;
                }
                final = Finals.IndexOf(trailing);
            }

            result.Append((char)(0xAC00 + (initial * 21 + Vowels.IndexOf(vowel)) * 28 + final));
        }
        return result.ToString();

        bool HasVowelAt(int index) => index < keys.Length && Vowels.Contains(keys[index]);
    }

    private static char? CombineVowels(char first, char second) => (first, second) switch
    {
        ('ㅗ', 'ㅏ') => 'ㅘ', ('ㅗ', 'ㅐ') => 'ㅙ', ('ㅗ', 'ㅣ') => 'ㅚ',
        ('ㅜ', 'ㅓ') => 'ㅝ', ('ㅜ', 'ㅔ') => 'ㅞ', ('ㅜ', 'ㅣ') => 'ㅟ',
        ('ㅡ', 'ㅣ') => 'ㅢ', _ => null
    };

    private static char? CombineFinals(char first, char second) => (first, second) switch
    {
        ('ㄱ', 'ㅅ') => 'ㄳ', ('ㄴ', 'ㅈ') => 'ㄵ', ('ㄴ', 'ㅎ') => 'ㄶ',
        ('ㄹ', 'ㄱ') => 'ㄺ', ('ㄹ', 'ㅁ') => 'ㄻ', ('ㄹ', 'ㅂ') => 'ㄼ',
        ('ㄹ', 'ㅅ') => 'ㄽ', ('ㄹ', 'ㅌ') => 'ㄾ', ('ㄹ', 'ㅍ') => 'ㄿ',
        ('ㄹ', 'ㅎ') => 'ㅀ', ('ㅂ', 'ㅅ') => 'ㅄ', _ => null
    };
}
