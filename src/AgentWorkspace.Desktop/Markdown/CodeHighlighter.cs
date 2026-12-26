namespace AgentWorkspace.Desktop.Markdown;

public enum TokenKind { Plain, Keyword, String, Comment, Number, Type }
public readonly record struct CodeToken(string Text, TokenKind Kind);

/// <summary>Small dependency-free lexer for code blocks. It classifies tokens; it does not parse. Unknown languages render as plain text.</summary>
public static class CodeHighlighter
{
    private sealed record Lang(HashSet<string> Keywords, string[] LineComments, bool BlockComments, bool SingleQuoteStrings, bool Backticks = false, bool TripleQuotes = false);

    private static HashSet<string> K(string s) => new(s.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static readonly Lang Rust = new(K("as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait true type unsafe use where while union macro_rules"), ["//"], true, false);
    private static readonly Lang CSharp = new(K("abstract as async await base bool break byte case catch char class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface internal is lock long namespace new null object operator out override params partial private protected public readonly record ref required return sbyte sealed set short sizeof static string struct switch this throw true try typeof uint ulong unsafe ushort using var virtual void volatile when where while with yield"), ["//"], true, false);
    private static readonly Lang C = new(K("alignas auto bool break case catch char class const constexpr continue default delete do double else enum explicit extern false float for friend goto if inline int long namespace new noexcept nullptr operator private protected public register return short signed sizeof static struct switch template this throw true try typedef typename union unsigned using virtual void volatile while #include #define #ifdef #ifndef #endif #if #else #pragma"), ["//"], true, false);
    private static readonly Lang Js = new(K("abstract any as async await boolean break case catch class const continue debugger declare default delete do else enum export extends false finally for from function get if implements import in instanceof interface let new null number of private protected public readonly return set static string super switch this throw true try type typeof undefined var void while yield"), ["//"], true, true, Backticks: true);
    private static readonly Lang Python = new(K("and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return True try while with yield match case self"), ["#"], false, true, TripleQuotes: true);
    private static readonly Lang Shell = new(K("if then else elif fi for while until do done case esac function in return exit export local readonly set unset echo cd source alias"), ["#"], false, true);
    private static readonly Lang Go = new(K("break case chan const continue default defer else fallthrough for func go goto if import interface map package range return select struct switch type var true false nil"), ["//"], true, false, Backticks: true);
    private static readonly Lang Java = new(K("abstract assert boolean break byte case catch char class const continue default do double else enum extends false final finally float for if implements import instanceof int interface long native new null package private protected public record return short static super switch synchronized this throw throws transient true try var void volatile while"), ["//"], true, false);
    private static readonly Lang Json = new(K("true false null"), [], false, false);
    private static readonly Lang Toml = new(K("true false"), ["#"], false, true);
    private static readonly Lang Yaml = new(K("true false null yes no on off"), ["#"], false, true);
    private static readonly Lang Sql = new(K("select from where insert into values update set delete create table index view drop alter add join inner left right outer on group by order having limit offset union all distinct as and or not null is in like between primary key foreign references begin commit rollback pragma SELECT FROM WHERE INSERT INTO VALUES UPDATE SET DELETE CREATE TABLE INDEX VIEW DROP ALTER ADD JOIN INNER LEFT RIGHT OUTER ON GROUP BY ORDER HAVING LIMIT OFFSET UNION ALL DISTINCT AS AND OR NOT NULL IS IN LIKE BETWEEN PRIMARY KEY FOREIGN REFERENCES BEGIN COMMIT ROLLBACK PRAGMA"), ["--"], true, true);
    private static readonly Lang Asm = new(K("mov push pop call ret jmp je jne jz jnz jg jl jge jle add sub mul imul div idiv inc dec cmp test and or xor not shl shr sar lea nop int db dw dd dq section global extern"), [";", "#"], false, false);

    private static Lang? Find(string? language) => (language ?? "").Trim().ToLowerInvariant() switch
    {
        "rust" or "rs" => Rust,
        "csharp" or "cs" or "c#" => CSharp,
        "c" or "cpp" or "c++" or "h" or "hpp" or "cc" or "cxx" => C,
        "js" or "javascript" or "ts" or "typescript" or "jsx" or "tsx" => Js,
        "py" or "python" => Python,
        "sh" or "bash" or "zsh" or "shell" or "console" or "powershell" or "ps1" => Shell,
        "go" or "golang" => Go,
        "java" or "kotlin" or "kt" => Java,
        "json" or "jsonc" or "jsonl" => Json,
        "toml" or "ini" => Toml,
        "yaml" or "yml" => Yaml,
        "sql" or "sqlite" => Sql,
        "asm" or "nasm" or "x86asm" or "s" => Asm,
        _ => null,
    };

    public static bool IsKnown(string? language) => Find(language) != null;

    public static List<CodeToken> Tokenize(string code, string? language)
    {
        var tokens = new List<CodeToken>();
        var lang = Find(language);
        if (lang == null || code.Length == 0) { if (code.Length > 0) tokens.Add(new CodeToken(code, TokenKind.Plain)); return tokens; }
        int i = 0, plainStart = 0;
        void FlushPlain(int end) { if (end > plainStart) tokens.Add(new CodeToken(code[plainStart..end], TokenKind.Plain)); }
        void Emit(int start, int end, TokenKind kind) { FlushPlain(start); tokens.Add(new CodeToken(code[start..end], kind)); plainStart = end; }

        while (i < code.Length)
        {
            var c = code[i];
            // comments
            var lineComment = false;
            foreach (var lc in lang.LineComments)
                if (string.CompareOrdinal(code, i, lc, 0, lc.Length) == 0) { lineComment = true; break; }
            if (lineComment)
            {
                var end = code.IndexOf('\n', i); if (end < 0) end = code.Length;
                Emit(i, end, TokenKind.Comment); i = end; continue;
            }
            if (lang.BlockComments && c == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal); end = end < 0 ? code.Length : end + 2;
                Emit(i, end, TokenKind.Comment); i = end; continue;
            }
            // strings
            if (lang.TripleQuotes && (c == '"' || c == '\'') && i + 2 < code.Length && code[i + 1] == c && code[i + 2] == c)
            {
                var end = code.IndexOf(new string(c, 3), i + 3, StringComparison.Ordinal); end = end < 0 ? code.Length : end + 3;
                Emit(i, end, TokenKind.String); i = end; continue;
            }
            if (c == '"' || (c == '\'' && lang.SingleQuoteStrings) || (c == '`' && lang.Backticks))
            {
                var end = ScanString(code, i, c, multiline: c == '`');
                Emit(i, end, TokenKind.String); i = end; continue;
            }
            if (c == '\'' && !lang.SingleQuoteStrings)
            {
                // character literal ('a', '\n', '\u{1F600}') but not a Rust lifetime ('a) or label
                var end = ScanCharLiteral(code, i);
                if (end > 0) { Emit(i, end, TokenKind.String); i = end; continue; }
                i++; continue;
            }
            // numbers
            if (char.IsAsciiDigit(c) && (i == 0 || !IsIdent(code[i - 1])))
            {
                var end = i + 1;
                while (end < code.Length && (char.IsAsciiLetterOrDigit(code[end]) || code[end] == '_' || (code[end] == '.' && end + 1 < code.Length && char.IsAsciiDigit(code[end + 1])))) end++;
                Emit(i, end, TokenKind.Number); i = end; continue;
            }
            // identifiers / keywords
            if (IsIdentStart(c) || (c == '#' && ReferenceEquals(lang, C)))
            {
                var end = i + 1;
                while (end < code.Length && IsIdent(code[end])) end++;
                var word = code[i..end];
                if (lang.Keywords.Contains(word)) Emit(i, end, TokenKind.Keyword);
                else if (char.IsAsciiLetterUpper(word[0]) && word.Length > 1 && !ReferenceEquals(lang, Sql) && !ReferenceEquals(lang, Shell) && !ReferenceEquals(lang, Json)) Emit(i, end, TokenKind.Type);
                i = end; continue;
            }
            i++;
        }
        FlushPlain(code.Length);
        return tokens;
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';
    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int ScanString(string s, int start, char quote, bool multiline)
    {
        var i = start + 1;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\') { i += 2; continue; }
            if (c == quote) return i + 1;
            if (c == '\n' && !multiline) return i;
            i++;
        }
        return s.Length;
    }

    private static int ScanCharLiteral(string s, int start)
    {
        var i = start + 1;
        if (i >= s.Length) return -1;
        if (s[i] == '\\')
        {
            var end = s.IndexOf('\'', i + 2);
            return end > 0 && end - start <= 12 && s.IndexOf('\n', i, end - i) < 0 ? end + 1 : -1;
        }
        return i + 1 < s.Length && s[i + 1] == '\'' && s[i] != '\'' ? i + 2 : -1;
    }
}
