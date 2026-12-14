using System.Text;
using System.Text.RegularExpressions;

namespace Verso.Core;

public static partial class EpubService
{
    internal static string? DetectParallelTextLanguage(string value)
    {
        var sample = new LanguageSample();
        sample.Add(value);
        return sample.Detect();
    }

    private sealed partial class LanguageSample
    {
        private const int SampleLimit = 16_000;
        private readonly StringBuilder text = new();
        public bool IsFull => text.Length >= SampleLimit;

        private static readonly (string Code, HashSet<string> Words)[] WordEvidence =
        [
            ("en", Words("the and that with were which from their would there they these because through could before without where")),
            ("fr", Words("avec dans avait elle était sont cette celui ceux leurs étant alors voici tandis depuis lorsque chaque encore jusqu entre")),
            ("de", Words("der die das und nicht sich eine eines wird über beim auch durch zwischen aber diese werden einen schon während")),
            ("es", Words("los las del una sus ella cuando porque entonces estaba también aquellos desde aunque hacia quien sobre mientras")),
            ("it", Words("della delle degli alla nella nelle sono stata quello questa quale dunque mentre anche dagli ciò tuttavia gli")),
            ("pt", Words("uma não são dos das pela pelas pelos numa quando então porque aquilo isto porém através senhora assim enquanto desse")),
            ("nl", Words("het niet worden zijn hebben maar deze tussen door waarin terwijl toen omdat zonder wordt zouden echter altijd eerst")),
            ("sv", Words("och det att inte från denna sedan mellan skulle även hade detta därför varit över deras under genom enligt")),
            ("pl", Words("jest oraz także przez tych którzy tego była było będą jednak przed który gdzie kiedy nich między")),
            ("tr", Words("bir ve için değil olan olarak sonra ancak daha başka böyle üzerine zaman hiçbir yine onların yalnız")),
            ("vi", Words("những được trong không người chúng như rằng mình đang hoặc này đó rồi trước giữa theo cùng thuộc")),
            ("ru", Words("что это который чтобы после когда однако только между потому хотя котором свой через также ещё затем")),
            ("uk", Words("що це який якщо проте тільки між тому хоча свій через після також від вже тому ще дуже")),
            ("bg", Words("това които който защото когато между тях неговата тяхната срещу също още отколкото както към")),
            ("ar", Words("الذي التي هؤلاء ذلك تلك بين بعد قبل حيث عندما هناك لذلك أيضا ليست ليس كانت الأمر جميع")),
            ("fa", Words("برای این آن است بود همچنین زیرا وقتی اکنون سپس باید باشد نیست خیلی دیگر چگونه میان همان چنین بسیاری")),
            ("ur", Words("اور ہیں ہے اسے انہوں کہتا کیونکہ لیکن ایسا تاکہ جبکہ اسی انھی نہیں کرنے جس انہیں"))
        ];

        private const string Simplified = "这说书过还对发经当为么后从现国开实听觉见长进读书与会无话叶体划风运难让边写给动应龙声处学旧认变关亲爱几间样终条广师观门问";
        private const string Traditional = "這說書過還對發經當為麼後從現國開實聽覺見長進讀書與會無話葉體劃風運難讓邊寫給動應龍聲處學舊認變關親愛幾間樣終條廣師觀門問";

        [GeneratedRegex(@"[\p{L}\p{M}]+", RegexOptions.CultureInvariant)]
        private static partial Regex WordTokens();

        public void Add(string body)
        {
            if (IsFull || body.Length == 0) return;
            if (text.Length > 0) text.Append(' ');
            var count = Math.Min(body.Length, SampleLimit - text.Length);
            if (count > 0 && count < body.Length && char.IsHighSurrogate(body[count - 1])) count--;
            text.Append(body.AsSpan(0, count));
        }

        public string? Detect(bool verifyDeclaration = false)
        {
            var sample = text.ToString();
            var letters = 0;
            var han = 0;
            var kana = 0;
            var hangul = 0;
            var greek = 0;
            var hebrew = 0;
            var thai = 0;
            var georgian = 0;
            var armenian = 0;
            var simplified = new HashSet<int>();
            var traditional = new HashSet<int>();
            foreach (var rune in sample.EnumerateRunes())
            {
                if (!Rune.IsLetter(rune)) continue;
                letters++;
                var code = rune.Value;
                switch (code)
                {
                    case >= 0x3400 and <= 0x9FFF or >= 0x20000 and <= 0x323AF:
                        han++;
                        if (code <= char.MaxValue && Simplified.Contains((char)code)) simplified.Add(code);
                        if (code <= char.MaxValue && Traditional.Contains((char)code)) traditional.Add(code);
                        break;
                    case >= 0x3040 and <= 0x30FF or >= 0xFF66 and <= 0xFF9D: kana++; break;
                    case >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F or >= 0xAC00 and <= 0xD7AF: hangul++; break;
                    case >= 0x0370 and <= 0x03FF or >= 0x1F00 and <= 0x1FFF: greek++; break;
                    case >= 0x05D0 and <= 0x05EA: hebrew++; break;
                    case >= 0x0E01 and <= 0x0E46: thai++; break;
                    case >= 0x10A0 and <= 0x10FF or >= 0x1C90 and <= 0x1CBF: georgian++; break;
                    case >= 0x0531 and <= 0x0587: armenian++; break;
                }
            }
            if (letters < (verifyDeclaration ? 64 : 12)) return null;
            bool Dominates(int count) => count >= 12 && count * 4 >= letters * 3;
            if (kana >= 4 && Dominates(kana + han)) return "ja";
            if (Dominates(han) && kana == 0)
            {
                if (traditional.Count >= simplified.Count + 2) return "zh-Hant";
                if (simplified.Count >= traditional.Count + 2) return "zh-Hans";
                return "zh";
            }
            if (Dominates(hangul)) return "ko";
            if (Dominates(greek)) return "el";
            if (Dominates(hebrew)) return "he";
            if (Dominates(thai)) return "th";
            if (Dominates(georgian)) return "ka";
            if (Dominates(armenian)) return "hy";

            // Closely related languages share letters and common words. Require multiple distinct cues
            // and a clear advantage over alternatives before using a non-declared language.
            var tokens = WordTokens().Matches(sample.Normalize()).Select(match => match.Value.ToLowerInvariant())
                .ToLookup(word => word, StringComparer.Ordinal);
            if (tokens.Count < 10) return null;
            var ranked = WordEvidence.Select(language =>
            {
                var matches = language.Words.Where(tokens.Contains).ToArray();
                return (language.Code, Count: matches.Length, Score: matches.Sum(word => Math.Min(3, tokens[word].Count())));
            }).OrderByDescending(item => item.Score).Take(2).ToArray();
            var best = ranked[0];
            var second = ranked[1];
            return best.Count >= (verifyDeclaration ? 6 : 4) &&
                best.Score >= second.Score + (verifyDeclaration ? 5 : 3) &&
                best.Score * 4 >= second.Score * 5 ? best.Code : null;
        }

        private static HashSet<string> Words(string values) => values.Split(' ').ToHashSet(StringComparer.Ordinal);
    }
}
