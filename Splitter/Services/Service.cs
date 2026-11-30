using Splitter;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Splitter.Services;

public static class Service
{
    public static Encoding DetectEncoding(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        var buf = new byte[8192];
        var n = fs.Read(buf, 0, buf.Length);

        if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) return new UTF8Encoding(false);
        if (n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) return Encoding.Unicode;
        if (n >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) return Encoding.BigEndianUnicode;

        var text = Encoding.ASCII.GetString(buf, 0, n);
        var m = Regex.Match(text, @"<\?xml[^>]*encoding\s*=\s*[""']([^""']+)[""']");
        if (m.Success)
        {
            var name = m.Groups[1].Value.ToLowerInvariant();
            return name switch
            {
                "utf-8" => new UTF8Encoding(false),
                "windows-1251" => Encoding.GetEncoding(1251),
                _ => new UTF8Encoding(false)
            };
        }
        return new UTF8Encoding(false);
    }

    private static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        CheckCharacters = false,
        CloseInput = true,
        IgnoreWhitespace = false
    };

    private static XmlWriterSettings FileWriterSettings() => new()
    {
        Encoding = new UTF8Encoding(false),
        OmitXmlDeclaration = false,
        Indent = true,
        IndentChars = "\t",
        NewLineHandling = NewLineHandling.Replace,
        NewLineChars = "\n",
        CheckCharacters = false,
        CloseOutput = true
    };

    private static XmlWriterSettings BufferWriterSettings() => new()
    {
        OmitXmlDeclaration = true,
        Indent = true,
        IndentChars = "\t",
        NewLineHandling = NewLineHandling.Replace,
        NewLineChars = "\n",
        CheckCharacters = false,
        CloseOutput = false
    };

    private static string BufferElement(XmlReader reader)
    {
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, BufferWriterSettings()))
        {
            w.WriteNode(reader, false);
        }
        return sb.ToString();
    }

    private static void SkipToOffers(XmlReader reader)
    {
        reader.MoveToContent();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offers")
            {
                reader.Read();
                return;
            }
        }
        throw new InvalidDataException("No <offers> block found");
    }

    // =========================================================
    // ===== Канонизация <param name="..."> и значений =========
    // =========================================================

    // Словарь единиц измерения. OrdinalIgnoreCase — сравнение регистронезависимое.
    // Кириллический °С → латинский °C (унификация).
    // ВНИМАНИЕ: милли/мега-пары (мВт/МВт, мВ/МВ, мА/МА) обрабатываются через TryResolveUnit,
    // который сохраняет регистр первой буквы исходного текста.
    private static readonly Dictionary<string, string> UnitsDict = new(StringComparer.OrdinalIgnoreCase)
    {
        // Строчные по стандарту
        ["кг"] = "кг", ["г"] = "г", ["т"] = "т", ["м"] = "м", ["мм"] = "мм",
        ["см"] = "см", ["дм"] = "дм", ["л"] = "л", ["мл"] = "мл", ["шт"] = "шт",
        ["ч"] = "ч", ["мин"] = "мин", ["сек"] = "сек", ["бар"] = "бар",
        ["об/мин"] = "об/мин", ["л/мин"] = "л/мин", ["кв.мм"] = "кв.мм",
        ["куб. м/ч"] = "куб. м/ч", ["кгс/см2"] = "кгс/см2",
        // С заглавной / смешанный регистр
        ["Вт"] = "Вт", ["кВт"] = "кВт", ["МВт"] = "МВт",
        ["В"] = "В", ["кВ"] = "кВ", ["А"] = "А", ["мА"] = "мА",
        ["Гц"] = "Гц", ["кГц"] = "кГц", ["МГц"] = "МГц",
        ["Па"] = "Па", ["кПа"] = "кПа", ["МПа"] = "МПа",
        ["дБ"] = "дБ", ["°C"] = "°C", ["DIN"] = "DIN", ["SAE"] = "SAE", ["IP"] = "IP",
        // Кириллическая °С → латинский °C (унификация)
        ["°С"] = "°C",
    };

    // Белый список сокращений СЕРЕДИНЫ строки (для NormalizeUnits).
    // Точка в этих сокращениях сохраняется, разделитель перед единицей не подменяется.
    private static readonly HashSet<string> WhiteListAbbr = new(StringComparer.OrdinalIgnoreCase)
    {
        "кв.", "куб.", "макс.", "мин.", "ном.", "об.", "шт.", "сек.",
        "тыс.", "млн.", "пропуск.", "вкл.", "выкл.", "диаметр.", "внутр.", "внешн.",
        "мес.", "град.", "л.с.", "гр."
    };

    // Узкий список сокращений КОНЦА строки (для EndsWithLegalAbbr в CleanEdges).
    // Только те, что в реальных прайсах действительно пишутся с точкой в конце названия.
    // Здесь НЕТ "диаметр.", "об.", "мин.", "макс.", "ном.", "кв.", "куб.", "пропуск.",
    // "вкл.", "выкл." — иначе точка заражает десятки обычных параметров.
    private static readonly HashSet<string> EndLegalAbbr = new(StringComparer.OrdinalIgnoreCase)
    {
        "шт.", "мес.", "град.", "л.с.", "гр.", "сек.", "внутр.", "внешн."
    };

    // Технические аббревиатуры, сохраняемые при CAPS→нормальном регистре
    private static readonly HashSet<string> TechAbbr = new(StringComparer.Ordinal)
    {
        "НАКС", "AWS", "LED", "USB", "LCD", "TIG", "MIG", "MMA", "AC/DC", "Wi-Fi",
        "КПД", "ПВ", "ГОСТ", "ТУ", "АКБ", "УЗО", "ДВС", "ЖК", "ИК", "УФ",
        "СИЗ", "МП", "ВД", "НД", "ХХ", "КНР", "РФ", "ЕС"
    };

    // Пытается разрешить единицу измерения с учётом милли/мега-пар.
    // Для мВт/МВт, мВ/МВ, мА/МА сохраняется регистр первой буквы исходного текста.
    private static bool TryResolveUnit(string rawUnit, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrEmpty(rawUnit)) return false;

        var lower = rawUnit.ToLowerInvariant();
        if (lower == "мвт")
        {
            canonical = rawUnit[0] == 'м' ? "мВт" : "МВт";
            return true;
        }
        if (lower == "мв")
        {
            canonical = rawUnit[0] == 'м' ? "мВ" : "МВ";
            return true;
        }
        if (lower == "ма")
        {
            canonical = rawUnit[0] == 'м' ? "мА" : "МА";
            return true;
        }

        if (UnitsDict.TryGetValue(rawUnit, out var dictVal))
        {
            canonical = dictVal;
            return true;
        }
        return false;
    }

    // Проверяет, заканчивается ли строка легальным КОНЕЧНЫМ сокращением из EndLegalAbbr.
    private static bool EndsWithLegalAbbr(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var abbr in EndLegalAbbr)
        {
            if (s.Length < abbr.Length) continue;
            if (s.EndsWith(abbr, StringComparison.OrdinalIgnoreCase))
            {
                int beforeIdx = s.Length - abbr.Length - 1;
                if (beforeIdx < 0) return true;
                if (!char.IsLetterOrDigit(s[beforeIdx])) return true;
            }
        }
        return false;
    }

    // Ступень 1 — очистка невидимых символов и мусора в начале/конце.
    // Точка в конце сохраняется ТОЛЬКО если строка заканчивается конечным сокращением
    // из узкого EndLegalAbbr (шт., мес., град., л.с., гр., сек., внутр., внешн.).
    private static string CleanEdges(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\uFEFF') continue;
            char ch = c;
            if (ch == '\u00A0' || ch == '\u202F' || ch == '\u2009') ch = ' ';
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == '\0') ch = ' ';
            sb.Append(ch);
        }
        var s = sb.ToString().Trim();
        s = s.TrimStart('.', ',', ':', ';', '!', '?', '…', '-', '–', '—', '*', '•', '/', '\\', ' ');
        s = s.TrimEnd(' ', '\t');

        // Сохраняем точку, только если хвост без точек — легальное конечное сокращение.
        var withoutDots = s.TrimEnd('.');
        if (EndsWithLegalAbbr(withoutDots + "."))
        {
            s = withoutDots.TrimEnd(',', ':', ';', '!', '?', '…', '-', '–', '—', '*', '•', ' ') + ".";
        }
        else
        {
            s = s.TrimEnd('.', ',', ':', ';', '!', '?', '…', '-', '–', '—', '*', '•', ' ');
        }
        return s;
    }

    // Ступень 2 — хирургическая нормализация середины
    private static string NormalizeMiddle(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if ((c == ',' || c == '.' || c == ':' || c == ';' || c == '!' || c == '?')
                && sb.Length > 0 && sb[^1] == ' ')
            {
                sb.Length--;
            }
            if ((c == ',' || c == '.' || c == ':') && sb.Length > 0 && sb[^1] == c)
                continue;
            sb.Append(c);
        }
        s = sb.ToString();

        var sb2 = new StringBuilder(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            sb2.Append(s[i]);
            if (s[i] == ',' && i + 1 < s.Length && char.IsLetter(s[i + 1]))
                sb2.Append(' ');
        }
        s = sb2.ToString();

        s = Regex.Replace(s, @" {2,}", " ");
        s = Regex.Replace(s, @"\(\s+", "(");
        s = Regex.Replace(s, @"\s+\)", ")");
        s = s.Replace('«', '"').Replace('»', '"').Replace('“', '"').Replace('”', '"');

        return s;
    }

    // Ступень 3 — единицы измерения.
    //   Шаг A — починка ошибочного разделителя . : ; перед единицей (TryResolveUnit).
    //           WhiteListAbbr (СЕРЕДИНА) по-прежнему защищает кв.мм, куб. м/ч, макс. давл.
    //   Шаг B — для каждого сегмента после ПЕРВОЙ запятой проверяем единицу перед скобкой
    //           и приводим её к каноническому виду.
    private static string NormalizeUnits(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;

        // ---- Шаг A: починка ошибочного разделителя ----
        bool changed = true;
        int guard = 0;
        while (changed && guard++ < 50)
        {
            changed = false;
            for (int i = s.Length - 1; i >= 0; i--)
            {
                var c = s[i];
                if (c != '.' && c != ':' && c != ';') continue;

                var before = s.Substring(0, i);
                var wordBeforeMatch = Regex.Match(before, @"(\S+)$");
                if (!wordBeforeMatch.Success) continue;

                var wordBefore = wordBeforeMatch.Value + c;
                if (WhiteListAbbr.Contains(wordBefore)) continue;

                var after = s.Substring(i + 1);
                var trimmedAfter = after.TrimStart();

                var (unit, suffix, remainder) = ParseUnitSegment(trimmedAfter);
                if (unit == null || !TryResolveUnit(unit, out var norm)) continue;

                var head = s.Substring(0, i).TrimEnd();
                var rebuilt = head + ", " + norm + suffix + remainder;
                if (rebuilt != s)
                {
                    s = rebuilt;
                    changed = true;
                }
                break;
            }
        }

        // ---- Шаг B: канонический регистр единиц в сегментах после первой запятой ----
        var segments = s.Split(',');
        if (segments.Length <= 1) return s;

        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0) sb.Append(',');
            var seg = segments[i];
            if (i == 0) { sb.Append(seg); continue; }

            var leadingLen = seg.Length - seg.TrimStart().Length;
            var trailingLen = seg.Length - seg.TrimEnd().Length;
            var leading = seg.Substring(0, leadingLen);
            var trailing = trailingLen > 0 ? seg.Substring(seg.Length - trailingLen) : "";
            var core = seg.Substring(leadingLen, seg.Length - leadingLen - trailingLen);

            if (core.Length > 0)
            {
                var parenIdx = core.IndexOf('(');
                string unitPart;
                string parenPart;
                if (parenIdx > 0)
                {
                    unitPart = core.Substring(0, parenIdx).TrimEnd();
                    parenPart = " " + core.Substring(parenIdx);
                }
                else
                {
                    unitPart = core;
                    parenPart = "";
                }
                if (unitPart.Length > 0 && TryResolveUnit(unitPart, out var norm))
                    core = norm + parenPart;
            }
            sb.Append(leading).Append(core).Append(trailing);
        }
        return sb.ToString();
    }

    // Разбирает хвост после ошибочного разделителя на (единица, скобочный суффикс, остаток).
    private static (string? Unit, string Suffix, string Remainder) ParseUnitSegment(string tail)
    {
        if (string.IsNullOrEmpty(tail)) return (null, "", "");

        int parenIdx = tail.IndexOf('(');
        int commaIdx = tail.IndexOf(',');
        int endUnit;
        if (parenIdx > 0 && (commaIdx < 0 || parenIdx < commaIdx)) endUnit = parenIdx;
        else if (commaIdx > 0) endUnit = commaIdx;
        else if (commaIdx == 0) return (null, "", tail);
        else endUnit = tail.Length;

        var unit = tail.Substring(0, endUnit).TrimEnd();
        var suffix = "";
        var remainder = "";
        int pos = endUnit;

        if (pos < tail.Length && tail[pos] == '(')
        {
            int close = tail.IndexOf(')', pos);
            if (close > pos)
            {
                suffix = " " + tail.Substring(pos, close - pos + 1);
                pos = close + 1;
            }
        }

        if (pos < tail.Length)
        {
            var after = tail.Substring(pos).TrimStart();
            if (after.StartsWith(","))
            {
                var restBody = after.Substring(1).TrimStart();
                if (restBody.Length > 0) remainder = ", " + restBody;
            }
            else if (after.Length > 0)
            {
                remainder = " " + after;
            }
        }

        return (unit.Length > 0 ? unit : null, suffix, remainder);
    }

    // Ступень 4 — регистр основной части до последней запятой
    private static string NormalizeMainCase(string s)
    {
        var idx = s.LastIndexOf(", ", StringComparison.Ordinal);
        if (idx < 0)
            return ApplyCase(s);
        var main = s.Substring(0, idx);
        var tail = s.Substring(idx);
        return ApplyCase(main) + tail;
    }

    private static string ApplyCase(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        bool hasLetters = false;
        bool allUpper = true;
        foreach (var c in s)
        {
            if (char.IsLetter(c))
            {
                hasLetters = true;
                if (!char.IsUpper(c)) { allUpper = false; break; }
            }
        }
        if (hasLetters && allUpper)
            return ToNormalCasePreserveTech(s);
        return UppercaseFirst(s);
    }

    // Поднимает первую букву. Префикс сохраняется (важно для 2-уровневый, 3-фазный).
    // Если буква стоит сразу после цифры (4х4) — регистр не поднимаем.
    private static string UppercaseFirst(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetter(s[i]))
            {
                if (char.IsUpper(s[i])) return s;
                if (i == 0 || !char.IsLetterOrDigit(s[i - 1]))
                    return s.Substring(0, i) + char.ToUpperInvariant(s[i]) + s.Substring(i + 1);
                return s;
            }
        }
        return s;
    }

    // Нормализует одно слово, сохраняя:
    //  - аббревиатуры из TechAbbr (включая составные через /: ГОСТ/ТУ)
    //  - коды вида IP23S, M12 (буква+цифра+...)
    //  - слова из заглавных латинских букв (B-LEVEL, AC-DC)
    private static string NormalizeWordPreserveTech(string word)
    {
        if (string.IsNullOrEmpty(word)) return word;
        var parts = word.Split('/');
        var sb = new StringBuilder(word.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append('/');
            var part = parts[i];
            if (string.IsNullOrEmpty(part)) continue;

            var clean = part.Trim('(', ')', '"', '-', ',', '.', '*', '•');
            bool isCodeLike = Regex.IsMatch(part, @"^[A-Za-zА-Яа-я]+\d+[A-Za-zА-Яа-я0-9]*$");
            bool isLatinCaps = part == part.ToUpperInvariant() && part.Any(c => c >= 'A' && c <= 'Z');

            if (TechAbbr.Contains(clean) || TechAbbr.Contains(part) || isCodeLike || isLatinCaps)
                sb.Append(part);
            else
                sb.Append(part.ToLowerInvariant());
        }
        return sb.ToString();
    }

    private static string ToNormalCasePreserveTech(string s)
    {
        var parts = s.Split(' ');
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(NormalizeWordPreserveTech(parts[i]));
        }
        return UppercaseFirst(sb.ToString());
    }

    // Публичная точка канонизации имени
    public static string CanonizeName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = CleanEdges(raw);
        if (s.Length == 0) return "";
        s = NormalizeMiddle(s);
        s = NormalizeUnits(s);
        s = NormalizeMainCase(s);
        return s.Trim();
    }

    // Ступень 5 — канонизация значения
    public static string CanonizeValue(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        bool lastWasSpace = false;
        foreach (var c in raw)
        {
            if (c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\uFEFF') continue;
            char ch = c;
            if (ch == '\u00A0' || ch == '\u202F' || ch == '\u2009') ch = ' ';
            if (ch == ' ')
            {
                if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    // Смысловой ключ для группировки памяти.
    // Хвост-единица разрешается через TryResolveUnit — милли/мега-пары не склеиваются.
    private static string SemanticKey(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        bool lastSpace = false;
        foreach (var c in raw)
        {
            if (c == '\u200B' || c == '\u200C' || c == '\u200D' || c == '\uFEFF') continue;
            char ch = c;
            if (ch == '\u00A0' || ch == '\u202F' || ch == '\u2009') ch = ' ';
            if (ch == '\r' || ch == '\n' || ch == '\t') ch = ' ';
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace) { sb.Append(' '); lastSpace = true; }
            }
            else
            {
                sb.Append(ch);
                lastSpace = false;
            }
        }
        var s = sb.ToString().Trim();
        s = Regex.Replace(s, @"\s+([,\.:;!?])", "$1");
        s = s.Replace('.', ',').Replace(':', ',').Replace(';', ',');
        s = Regex.Replace(s, @",{2,}", ",");
        s = s.TrimEnd(',', ' ', '!', '?');

        var lastComma = s.LastIndexOf(',');
        if (lastComma < 0) return s.ToLowerInvariant();

        var head = s.Substring(0, lastComma).ToLowerInvariant();
        var tailRaw = s.Substring(lastComma + 1).Trim();

        if (tailRaw.Length > 0 && TryResolveUnit(tailRaw, out var resolved))
            return head + "," + resolved;
        return head + "," + tailRaw.ToLowerInvariant();
    }

    private static bool HasCommaBeforeUnit(string s)
    {
        var idx = s.LastIndexOf(", ", StringComparison.Ordinal);
        if (idx < 0) return false;
        var tail = s.Substring(idx + 2).Trim();
        var bracketIdx = tail.IndexOf('(');
        if (bracketIdx > 0) tail = tail.Substring(0, bracketIdx).TrimEnd();
        return UnitsDict.ContainsKey(tail);
    }

    private static bool IsAllCaps(string s)
    {
        bool hasLetters = false;
        foreach (var c in s)
        {
            if (char.IsLetter(c))
            {
                hasLetters = true;
                if (!char.IsUpper(c)) return false;
            }
        }
        return hasLetters;
    }

    // Строит память по файлу: группировка по SemanticKey + голосование по 4 приоритетам.
    private static Dictionary<string, string> BuildMemory(Dictionary<string, int> rawCounts)
    {
        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var raw in rawCounts.Keys)
        {
            var key = SemanticKey(raw);
            if (string.IsNullOrEmpty(key)) continue;
            if (!groups.TryGetValue(key, out var list))
                groups[key] = list = new List<string>();
            list.Add(raw);
        }

        var memory = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in groups)
        {
            var candidates = kv.Value;
            var scored = candidates
                .Select(raw =>
                {
                    var canon = CanonizeName(raw);
                    int score = 0;
                    if (HasCommaBeforeUnit(canon)) score += 10000;        // Приоритет 1
                    if (!IsAllCaps(raw)) score += 1000;                   // Приоритет 2
                    if (!canon.EndsWith(".")) score += 500;               // Бонус: чистый хвост без точки
                    score += rawCounts.GetValueOrDefault(raw, 0);         // Приоритет 3
                    return (raw, canon, score);
                })
                .OrderByDescending(x => x.score)
                .ToList();

            var best = scored.Count > 0 ? scored[0].canon : "";
            if (string.IsNullOrEmpty(best)) continue;
            foreach (var raw in candidates)
                memory[raw] = best;
        }
        return memory;
    }

    // =========================================================
    // ===== Analyze ===========================================
    // =========================================================

    public static AnalysisResult Analyze(string filePath, Encoding encoding, string sessionDir)
    {
        var result = new AnalysisResult();
        var categories = new List<CategoryInfo>();
        var categoriesById = new Dictionary<int, CategoryInfo>();
        var children = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        var offerCountByCat = new Dictionary<int, int>();
        var uniqueParams = new Dictionary<string, UniqueParamInfo>(StringComparer.Ordinal);

        // === Проход 1: категории ===
        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "yml_catalog")
                throw new InvalidDataException("Not a YML/XML catalog (<yml_catalog> not found)");

            bool foundCategories = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "categories")
                {
                    foundCategories = true;
                    break;
                }
            }
            if (!foundCategories) throw new InvalidDataException("No <categories> block");

            reader.Read();
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "categories"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "category")
                {
                    var idStr = reader.GetAttribute("id");
                    if (idStr == null) { reader.Skip(); continue; }
                    var id = int.Parse(idStr, CultureInfo.InvariantCulture);
                    var parentStr = reader.GetAttribute("parentId");
                    int? parentId = parentStr != null ? int.Parse(parentStr, CultureInfo.InvariantCulture) : null;
                    var name = reader.ReadElementContentAsString();

                    var cat = new CategoryInfo(id, name, parentId);
                    categories.Add(cat);
                    categoriesById[id] = cat;
                    if (parentId.HasValue)
                    {
                        if (!children.TryGetValue(parentId.Value, out var list))
                            children[parentId.Value] = list = new List<int>();
                        list.Add(id);
                    }
                    else roots.Add(id);
                    continue;
                }
                reader.Read();
            }
        }

        // === Проход 2: подсчёт сырых имён (для памяти) ===
        var rawNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);
                    foreach (var p in el.Elements("param"))
                    {
                        var rawName = p.Attribute("name")?.Value ?? "";
                        if (string.IsNullOrEmpty(rawName)) continue;
                        rawNameCounts[rawName] = rawNameCounts.GetValueOrDefault(rawName) + 1;
                    }
                    continue;
                }
                reader.Read();
            }
        }

        var memory = BuildMemory(rawNameCounts);
        try
        {
            var json = JsonSerializer.Serialize(memory);
            File.WriteAllText(Path.Combine(sessionDir, "memory.json"), json, Encoding.UTF8);
        }
        catch { /* вспомогательный артефакт, сбой записи не критичен */ }

        // === Проход 3: статистика с памятью ===
        var nameFixes = new Dictionary<(string Before, string After), int>();
        var valueFixes = new Dictionary<(string Param, string Before, string After), int>();
        var duplicateCuts = new Dictionary<(string Param, string Value), int>();

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    result.TotalOffers++;
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);

                    var seenParams = new HashSet<(string Name, string Value)>();
                    var perOfferNameFixes = new HashSet<(string Before, string After)>();
                    var perOfferValueFixes = new HashSet<(string Param, string Before, string After)>();

                    foreach (var p in el.Elements("param"))
                    {
                        var rawName = p.Attribute("name")?.Value ?? "";
                        var rawValue = p.Value;

                        var canonName = !string.IsNullOrEmpty(rawName) && memory.TryGetValue(rawName, out var m)
                            ? m
                            : CanonizeName(rawName);
                        var canonValue = CanonizeValue(rawValue);

                        if (!string.IsNullOrEmpty(canonName))
                        {
                            if (!uniqueParams.TryGetValue(canonName, out var info))
                            {
                                info = new UniqueParamInfo { Name = canonName };
                                uniqueParams[canonName] = info;
                            }
                            info.Count++;
                            if (!string.IsNullOrEmpty(canonValue) && info.Examples.Count < 3 && !info.Examples.Contains(canonValue))
                                info.Examples.Add(canonValue);
                        }

                        if (!string.IsNullOrEmpty(rawName) && rawName != canonName)
                        {
                            var afterDisplay = string.IsNullOrEmpty(canonName)
                                ? "[удалён пустой параметр]"
                                : canonName;
                            perOfferNameFixes.Add((rawName, afterDisplay));
                        }

                        if (rawValue != canonValue && !string.IsNullOrEmpty(canonName))
                            perOfferValueFixes.Add((canonName, rawValue, canonValue));

                        if (!string.IsNullOrEmpty(canonName))
                        {
                            var pkey = (canonName, canonValue);
                            if (!seenParams.Add(pkey))
                                duplicateCuts[pkey] = duplicateCuts.GetValueOrDefault(pkey) + 1;
                        }
                    }

                    foreach (var key in perOfferNameFixes)
                        nameFixes[key] = nameFixes.GetValueOrDefault(key) + 1;
                    foreach (var key in perOfferValueFixes)
                        valueFixes[key] = valueFixes.GetValueOrDefault(key) + 1;

                    var catIdStr = el.Element("categoryId")?.Value.Trim();
                    int? catId = int.TryParse(catIdStr, out var c) ? c : null;

                    var priceEl = el.Element("price");
                    var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                    if (priceEmpty) result.OffersWithEmptyPrice++;

                    var hasQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                    if (!hasQty) result.OffersWithMissingQuantity++;

                    if (catId == null)
                    {
                        result.OffersWithMissingCategoryId++;
                        result.OrphanOffers++;
                    }
                    else if (!categoriesById.ContainsKey(catId.Value))
                    {
                        result.OrphanOffers++;
                    }
                    else
                    {
                        offerCountByCat[catId.Value] = offerCountByCat.GetValueOrDefault(catId.Value) + 1;
                    }
                    continue;
                }
                reader.Read();
            }
        }

        result.TotalCategories = categories.Count;
        result.TotalRootCategories = roots.Count;
        result.UniqueParams = uniqueParams.Values.ToList();

        result.NameFixes = nameFixes
            .Select(kv => new NameFixInfo { Before = kv.Key.Before, After = kv.Key.After, OfferCount = kv.Value })
            .OrderByDescending(x => x.OfferCount)
            .ThenBy(x => x.Before, StringComparer.Ordinal)
            .ToList();

        result.ValueFixes = valueFixes
            .Select(kv => new ValueFixInfo { ParamName = kv.Key.Param, Before = kv.Key.Before, After = kv.Key.After, OfferCount = kv.Value })
            .OrderByDescending(x => x.OfferCount)
            .ThenBy(x => x.ParamName, StringComparer.Ordinal)
            .ThenBy(x => x.Before, StringComparer.Ordinal)
            .ToList();

        result.DuplicateCuts = duplicateCuts
            .Select(kv => new DuplicateCutInfo { ParamName = kv.Key.Param, Value = kv.Key.Value, CutCount = kv.Value })
            .OrderByDescending(x => x.CutCount)
            .ThenBy(x => x.ParamName, StringComparer.Ordinal)
            .ToList();

        foreach (var rootId in roots)
        {
            var branch = new HashSet<int> { rootId };
            var stack = new Stack<int>(); stack.Push(rootId);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (children.TryGetValue(cur, out var kids))
                    foreach (var k in kids)
                        if (branch.Add(k)) stack.Push(k);
            }
            var childCount = branch.Count - 1;
            var offerCount = 0;
            foreach (var cid in branch) offerCount += offerCountByCat.GetValueOrDefault(cid, 0);

            var name = categoriesById[rootId].Name;
            if (offerCount == 0)
                result.EmptyRootCategories.Add(new EmptyRootCategory(rootId, name, childCount));
            else
                result.RootCategories.Add(new RootCategoryInfo(rootId, name, childCount, offerCount));
        }

        return result;
    }

    // =========================================================
    // ===== Split =============================================
    // =========================================================

    public static SplitResult Split(string filePath, string outputDir, Encoding encoding, SplitOptions options)
    {
        foreach (var f in Directory.GetFiles(outputDir, "*.xml"))
        {
            if (Path.GetFileName(f).ToLower() != "input.xml")
                File.Delete(f);
        }
        foreach (var f in Directory.GetFiles(outputDir, "foxweld_split_*.zip")) File.Delete(f);

        var memory = new Dictionary<string, string>(StringComparer.Ordinal);
        var memPath = Path.Combine(outputDir, "memory.json");
        if (File.Exists(memPath))
        {
            try
            {
                var json = File.ReadAllText(memPath);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (loaded != null) memory = loaded;
            }
            catch { /* fallback — пустая память */ }
        }

        var categories = new List<CategoryInfo>();
        var categoriesById = new Dictionary<int, CategoryInfo>();
        var children = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        string? ymlDate = null;
        var shopChildren = new List<string>();

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "yml_catalog")
                throw new InvalidDataException("Not a YML/XML catalog");

            ymlDate = reader.GetAttribute("date");

            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "shop") break;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement) break;
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "categories") break;
                shopChildren.Add(BufferElement(reader));
            }

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "categories")
                throw new InvalidDataException("No <categories> block");

            reader.Read();
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "categories"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "category")
                {
                    var idStr = reader.GetAttribute("id")!;
                    var id = int.Parse(idStr, CultureInfo.InvariantCulture);
                    var parentStr = reader.GetAttribute("parentId");
                    int? parentId = parentStr != null ? int.Parse(parentStr, CultureInfo.InvariantCulture) : null;
                    var name = reader.ReadElementContentAsString();

                    var cat = new CategoryInfo(id, name, parentId);
                    categories.Add(cat);
                    categoriesById[id] = cat;
                    if (parentId.HasValue)
                    {
                        if (!children.TryGetValue(parentId.Value, out var list))
                            children[parentId.Value] = list = new List<int>();
                        list.Add(id);
                    }
                    else roots.Add(id);
                    continue;
                }
                reader.Read();
            }
        }

        var catToRoot = new Dictionary<int, int>();
        var rootBranches = new Dictionary<int, HashSet<int>>();
        foreach (var rootId in roots)
        {
            var branch = new HashSet<int> { rootId };
            var stack = new Stack<int>(); stack.Push(rootId);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (children.TryGetValue(cur, out var kids))
                    foreach (var k in kids)
                        if (branch.Add(k)) stack.Push(k);
            }
            rootBranches[rootId] = branch;
            foreach (var cid in branch) catToRoot[cid] = rootId;
        }

        var offersPerRoot = new Dictionary<int, int>();
        var rootOffersRaw = new Dictionary<int, List<string>>();
        foreach (var rootId in roots) rootOffersRaw[rootId] = new List<string>();
        var orphanOffersRaw = new List<string>();
        var orphans = 0;

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);
                    var catIdStr = el.Element("categoryId")?.Value.Trim();
                    int? catId = int.TryParse(catIdStr, out var c) ? c : null;

                    if (catId.HasValue && catToRoot.TryGetValue(catId.Value, out var rootId))
                    {
                        offersPerRoot[rootId] = offersPerRoot.GetValueOrDefault(rootId) + 1;
                        rootOffersRaw[rootId].Add(raw);
                    }
                    else
                    {
                        orphans++;
                        orphanOffersRaw.Add(raw);
                    }
                    continue;
                }
                reader.Read();
            }
        }

        var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var zipFileNames = new List<string>();
        var paramsCoveredAtMap = new Dictionary<int, int>();
        foreach (var rootId in roots) paramsCoveredAtMap[rootId] = 0;

        int priceEmptyInResult = 0;

        if (options.SplitMode == "original" || options.SplitMode == "both")
        {
            var zip = CreateZip("original", ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, memory, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }
        if (options.SplitMode == "optimized" || options.SplitMode == "both")
        {
            var secondMode = options.SplitMode == "both"
                ? (options.BothWithPatch ? "optimized_patched" : "optimized")
                : "optimized";

            var zip = CreateZip(secondMode, ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, memory, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }
        else if (options.SplitMode == "optimized_patched")
        {
            var zip = CreateZip("optimized_patched", ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, memory, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }

        var result = new SplitResult
        {
            OrphanOffers = orphans,
            OrphansFileCreated = orphans > 0,
            OffersWithEmptyPriceInResult = priceEmptyInResult,
            SplitMode = options.SplitMode,
            ZipFileNames = zipFileNames
        };

        foreach (var rootId in roots)
        {
            if (offersPerRoot.GetValueOrDefault(rootId) == 0)
            {
                result.EmptyRootCategories.Add(new EmptyRootCategory(
                    rootId, categoriesById[rootId].Name, rootBranches[rootId].Count - 1));
                continue;
            }
            result.Files.Add(new SplitFileReport
            {
                FileName = $"{rootId}_{Translit.ToFilenamePart(categoriesById[rootId].Name)}.xml",
                RootCategoryId = rootId,
                RootCategoryName = categoriesById[rootId].Name,
                ChildCategoryCount = rootBranches[rootId].Count - 1,
                OfferCount = rootOffersRaw[rootId].Count,
                ParamsCoveredAt = paramsCoveredAtMap[rootId]
            });
        }

        return result;
    }

    private static string CreateZip(
        string mode,
        string timestamp,
        string outputDir,
        string? ymlDate,
        List<string> shopChildren,
        List<CategoryInfo> categories,
        Dictionary<int, CategoryInfo> categoriesById,
        List<int> roots,
        Dictionary<int, HashSet<int>> rootBranches,
        Dictionary<int, List<string>> rootOffersRaw,
        List<string> orphanOffersRaw,
        Dictionary<int, int> offersPerRoot,
        SplitOptions options,
        Dictionary<string, string> memory,
        Dictionary<int, int> paramsCoveredAtMap,
        out int priceEmptyInResult)
    {
        priceEmptyInResult = 0;
        bool applyPatches = (mode == "optimized_patched");
        bool isOptimized = (mode == "optimized" || mode == "optimized_patched");

        HashSet<string>? excludedNorm = applyPatches
            ? new HashSet<string>(options.ExcludedParams.Select(CanonizeName), StringComparer.Ordinal)
            : null;

        var zipName = $"foxweld_split_{mode}_{timestamp}.zip";
        var zipPath = Path.Combine(outputDir, zipName);

        bool hasDefaultPrice = !string.IsNullOrWhiteSpace(options.DefaultPrice);
        bool hasDefaultQty = !string.IsNullOrWhiteSpace(options.DefaultQuantity);
        bool hasQtyTag = !string.IsNullOrWhiteSpace(options.QuantityTag);

        using (var zipStream = File.Create(zipPath))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            foreach (var rootId in roots)
            {
                if (offersPerRoot.GetValueOrDefault(rootId) == 0) continue;

                var cat = categoriesById[rootId];
                var baseName = $"{rootId}_{Translit.ToFilenamePart(cat.Name)}";
                var fileName = $"{baseName}.xml";

                var entry = archive.CreateEntry(fileName, CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                using (var writer = XmlWriter.Create(entryStream, FileWriterSettings()))
                {
                    WriteHeader(writer, ymlDate, shopChildren, categories, rootBranches[rootId]);

                    var offersList = rootOffersRaw[rootId];

                    if (applyPatches)
                    {
                        offersList = offersList
                            .Select(r => PatchOfferElement(r, memory, excludedNorm!))
                            .ToList();
                    }

                    if (isOptimized)
                    {
                        var optResult = OptimizeOffersOrder(offersList);
                        offersList = optResult.SortedOffers;
                        paramsCoveredAtMap[rootId] = optResult.ParamsCoveredAt;
                    }

                    foreach (var raw in offersList)
                    {
                        var el = XElement.Parse(raw);
                        var hasExistingQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                        var priceEl = el.Element("price");
                        var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                        if (priceEmpty && !hasDefaultPrice) priceEmptyInResult++;

                        using (var srOffer = new StringReader(raw))
                        using (var offerReader = XmlReader.Create(srOffer, ReaderSettings()))
                        {
                            offerReader.MoveToContent();
                            WriteOfferStreaming(writer, offerReader, options, applyPatches, excludedNorm, memory,
                                hasExistingQty, hasDefaultPrice, hasDefaultQty, hasQtyTag);
                        }
                    }

                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                }
            }

            if (orphanOffersRaw.Count > 0)
            {
                var entry = archive.CreateEntry("_orphans.xml", CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                using (var writer = XmlWriter.Create(entryStream, FileWriterSettings()))
                {
                    var allIds = new HashSet<int>(categoriesById.Keys);
                    WriteHeader(writer, ymlDate, shopChildren, categories, allIds);

                    foreach (var raw in orphanOffersRaw)
                    {
                        var el = XElement.Parse(raw);
                        var hasExistingQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                        var priceEl = el.Element("price");
                        var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                        if (priceEmpty && !hasDefaultPrice) priceEmptyInResult++;

                        using (var srOffer = new StringReader(raw))
                        using (var offerReader = XmlReader.Create(srOffer, ReaderSettings()))
                        {
                            offerReader.MoveToContent();
                            WriteOfferStreaming(writer, offerReader, options, applyPatches, excludedNorm, memory,
                                hasExistingQty, hasDefaultPrice, hasDefaultQty, hasQtyTag);
                        }
                    }

                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                }
            }
        }
        return zipName;
    }

    private static string PatchOfferElement(string rawXml, Dictionary<string, string> memory, HashSet<string> excludedNorm)
    {
        XElement el;
        try
        {
            el = XElement.Parse(rawXml, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return rawXml;
        }

        var seen = new HashSet<(string Name, string Value)>();
        var toRemove = new List<XElement>();

        foreach (var p in el.Elements("param").ToList())
        {
            if (p.HasElements) { toRemove.Add(p); continue; }
            var nameAttr = p.Attribute("name");
            if (nameAttr == null) continue;

            var rawName = nameAttr.Value;
            var canonName = memory.TryGetValue(rawName, out var m) ? m : CanonizeName(rawName);
            var canonValue = CanonizeValue(p.Value);

            if (string.IsNullOrEmpty(canonName)) { toRemove.Add(p); continue; }
            if (excludedNorm.Contains(canonName)) { toRemove.Add(p); continue; }
            if (!seen.Add((canonName, canonValue))) { toRemove.Add(p); continue; }

            nameAttr.Value = canonName;
            p.Value = canonValue;
        }

        foreach (var r in toRemove)
        {
            var prev = r.PreviousNode;
            if (prev is XText prevText && string.IsNullOrWhiteSpace(prevText.Value))
                prevText.Remove();
            r.Remove();
        }

        var sb = new StringBuilder();
        using (var xw = XmlWriter.Create(sb, new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            CheckCharacters = false,
            CloseOutput = false
        }))
        {
            el.Save(xw);
        }
        return sb.ToString();
    }

    private static (List<string> SortedOffers, int ParamsCoveredAt) OptimizeOffersOrder(List<string> offers)
    {
        if (offers.Count == 0) return (offers, 0);

        var parsedOffers = new List<(string Raw, HashSet<string> Params)>();
        var uncovered = new HashSet<string>();

        foreach (var raw in offers)
        {
            var el = XElement.Parse(raw);
            var pSet = new HashSet<string>();
            foreach (var p in el.Elements("param"))
            {
                var pName = p.Attribute("name")?.Value;
                if (!string.IsNullOrEmpty(pName))
                {
                    pSet.Add(pName);
                    uncovered.Add(pName);
                }
            }
            parsedOffers.Add((raw, pSet));
        }

        var sorted = new List<string>();
        var used = new bool[parsedOffers.Count];

        while (uncovered.Count > 0)
        {
            int bestIdx = -1;
            int maxGain = -1;

            for (int i = 0; i < parsedOffers.Count; i++)
            {
                if (used[i]) continue;

                int gain = 0;
                foreach (var p in parsedOffers[i].Params)
                {
                    if (uncovered.Contains(p)) gain++;
                }

                if (gain > maxGain)
                {
                    maxGain = gain;
                    bestIdx = i;
                }

                if (maxGain == uncovered.Count) break;
            }

            if (bestIdx == -1 || maxGain == 0) break;

            used[bestIdx] = true;
            sorted.Add(parsedOffers[bestIdx].Raw);

            foreach (var p in parsedOffers[bestIdx].Params)
            {
                uncovered.Remove(p);
            }
        }

        int coveredAt = sorted.Count;

        for (int i = 0; i < parsedOffers.Count; i++)
        {
            if (!used[i])
            {
                sorted.Add(parsedOffers[i].Raw);
            }
        }

        return (sorted, coveredAt);
    }

    private static void WriteHeader(XmlWriter writer, string? ymlDate, List<string> shopChildren,
        List<CategoryInfo> allCategories, HashSet<int> branchIds)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("yml_catalog");
        if (ymlDate != null) writer.WriteAttributeString("date", ymlDate);
        writer.WriteRaw("\n");
        writer.WriteStartElement("shop");
        foreach (var child in shopChildren)
        {
            writer.WriteRaw("\n");
            writer.WriteRaw(child);
        }

        writer.WriteRaw("\n");
        writer.WriteStartElement("categories");
        foreach (var cat in allCategories)
        {
            if (!branchIds.Contains(cat.Id)) continue;
            writer.WriteRaw("\n\t");
            writer.WriteStartElement("category");
            writer.WriteAttributeString("id", cat.Id.ToString(CultureInfo.InvariantCulture));
            if (cat.ParentId.HasValue)
                writer.WriteAttributeString("parentId", cat.ParentId.Value.ToString(CultureInfo.InvariantCulture));
            writer.WriteString(cat.Name);
            writer.WriteEndElement();
        }
        writer.WriteRaw("\n");
        writer.WriteEndElement();
        writer.WriteRaw("\n");
        writer.WriteStartElement("offers");
    }

    private static void FlushPending(XmlWriter writer, StringBuilder pending)
    {
        if (pending.Length > 0)
        {
            writer.WriteWhitespace(pending.ToString());
            pending.Clear();
        }
    }

    private static void WriteOfferStreaming(
        XmlWriter writer, XmlReader reader, SplitOptions options,
        bool applyPatches, HashSet<string>? excludedNorm,
        Dictionary<string, string> memory,
        bool hasExistingQty, bool hasDefaultPrice, bool hasDefaultQty, bool hasQtyTag)
    {
        writer.WriteRaw("\n");
        writer.WriteStartElement("offer");
        if (reader.HasAttributes)
        {
            for (int i = 0; i < reader.AttributeCount; i++)
            {
                reader.MoveToAttribute(i);
                writer.WriteAttributeString(reader.Name, reader.Value);
            }
            reader.MoveToElement();
        }

        if (reader.IsEmptyElement)
        {
            writer.WriteEndElement();
            reader.Read();
            return;
        }

        reader.Read();
        bool priceWritten = false;
        bool qtyInserted = false;

        StringBuilder? pendingWs = applyPatches ? new StringBuilder() : null;
        HashSet<(string, string)>? seenParams = applyPatches ? new HashSet<(string, string)>() : null;

        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offer") break;

            if (reader.NodeType == XmlNodeType.Element)
            {
                var name = reader.LocalName;

                if (name == "param" && applyPatches)
                {
                    pendingWs!.Clear();

                    var rawName = reader.GetAttribute("name") ?? "";
                    string content;
                    try
                    {
                        content = reader.ReadElementContentAsString();
                    }
                    catch (XmlException)
                    {
                        try { reader.Skip(); } catch { }
                        continue;
                    }

                    var canonName = memory.TryGetValue(rawName, out var m) ? m : CanonizeName(rawName);
                    var canonValue = CanonizeValue(content);

                    if (string.IsNullOrEmpty(canonName)) continue;
                    if (excludedNorm!.Contains(canonName)) continue;
                    if (!seenParams!.Add((canonName, canonValue))) continue;

                    writer.WriteRaw("\n   ");
                    writer.WriteStartElement("param");
                    writer.WriteAttributeString("name", canonName);
                    writer.WriteString(canonValue);
                    writer.WriteEndElement();
                    continue;
                }

                if (applyPatches) FlushPending(writer, pendingWs!);

                if (name == "price")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement("price");
                    if (!string.IsNullOrWhiteSpace(val)) writer.WriteString(val);
                    else if (hasDefaultPrice) writer.WriteString(options.DefaultPrice!);
                    writer.WriteFullEndElement();
                    priceWritten = true;
                    continue;
                }

                if (name == "currencyId")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement("currencyId");
                    if (!string.IsNullOrEmpty(val)) writer.WriteString(val);
                    writer.WriteEndElement();

                    if (!hasExistingQty && !qtyInserted && hasQtyTag && hasDefaultQty)
                    {
                        writer.WriteRaw("\n   ");
                        writer.WriteElementString(options.QuantityTag!, options.DefaultQuantity!);
                        qtyInserted = true;
                    }
                    continue;
                }

                if (name is "count" or "quantity" or "stock")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement(name);
                    if (!string.IsNullOrWhiteSpace(val)) writer.WriteString(val);
                    else if (hasDefaultQty) writer.WriteString(options.DefaultQuantity!);
                    writer.WriteEndElement();
                    qtyInserted = true;
                    continue;
                }

                writer.WriteNode(reader, false);
                continue;
            }

            if (reader.NodeType == XmlNodeType.EndElement)
            {
                reader.Read();
                continue;
            }

            if (applyPatches)
            {
                if (reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.SignificantWhitespace)
                {
                    pendingWs!.Append(reader.Value);
                    reader.Read();
                    continue;
                }
                FlushPending(writer, pendingWs!);
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    writer.WriteWhitespace(reader.Value); break;
                case XmlNodeType.Text:
                    writer.WriteString(reader.Value); break;
                case XmlNodeType.CDATA:
                    writer.WriteCData(reader.Value); break;
                case XmlNodeType.Comment:
                    writer.WriteComment(reader.Value); break;
            }
            reader.Read();
        }

        if (applyPatches) FlushPending(writer, pendingWs!);

        if (!priceWritten && hasDefaultPrice)
        {
            writer.WriteStartElement("price");
            writer.WriteString(options.DefaultPrice!);
            writer.WriteFullEndElement();
        }

        writer.WriteEndElement();
        reader.Read();
    }
}