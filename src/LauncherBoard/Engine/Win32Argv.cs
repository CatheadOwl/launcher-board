using System.Text;

namespace LauncherBoard.Engine;

/* Win32 command-line lexer. The typed one-liner is a Win32
 * command line, not a shell script: it is split under the REAL CommandLineToArgvW rules -
 * the de-facto contract of every launcher-class tool (Windows Terminal ships its own
 * quote-aware splitter for the same job; VS Code's string-vs-array duality is shell-vs-
 * argv, and our manifest only has the argv shape: run + args). Pure C#, no P/Invoke, so
 * --verify pins it anywhere; the verify probe differential-tests this against the real
 * CommandLineToArgvW as the oracle (corpus in Verify.cs). SplitRest below is a faithful
 * port of the MSVCRT argument-parsing canon (bug-for-bug Wine shcore reimplementation,
 * oracle-confirmed case by case); do not "simplify" it back to textbook pairing.
 *
 * The real API's rules:
 *  - argv[0] is special (quoted-program convention): leading whitespace yields an EMPTY
 *    argv[0] (the API does not skip it); a line opening with a quote takes the program
 *    name up to the NEXT quote with NO escape handling, so "C:\Program Files\x.exe"
 *    splits right even with trailing backslashes; otherwise it runs verbatim to the
 *    first whitespace (mid-token quotes included - a"b"c as a whole line is one token);
 *  - later tokens follow the CRT argument rules: whitespace outside quotes delimits;
 *    a quote run counts mod 3 - the first quote opens (or keeps) quoting, every two
 *    more emit ONE literal '"', a 3n+2 run closes; a backslash run right before a quote
 *    halves (2n -> n backslashes and the quote counts, 2n+1 -> n backslashes plus a
 *    literal quote that never touches the quoting state); backslashes not before a
 *    quote are all literal; after a quoted run closes the token continues glued until
 *    whitespace; an unterminated run ends at end-of-line.
 * Shell semantics (cmd builtins, redirects, %VAR%, ^) are NOT part of the contract:
 * callers wanting them prefix the line with `cmd /c ...` themselves. The stored run+args
 * are the canonical form afterwards; the typed line is input syntax only. */
public static class Win32Argv
{
    public static IReadOnlyList<string> Split(string? line)
    {
        var args = new List<string>();
        if (line is null || line.Length == 0) return args;

        // Leading whitespace: the oracle serves an empty argv[0], it does not skip.
        if (line[0] == ' ' || line[0] == '\t')
        {
            args.Add("");
            return args.Concat(SplitRest(line)).ToList();
        }

        // Quoted program name: scan to the next quote, backslashes literal (no \-rules).
        if (line[0] == '"')
        {
            var end = line.IndexOf('"', 1);
            if (end < 0)
            {
                args.Add(line[1..]); // unterminated: the rest of the line is the program
                return args;
            }
            args.Add(line[1..end]);
            return args.Concat(SplitRest(line[(end + 1)..])).ToList();
        }

        // Plain program name: verbatim to the first whitespace, quotes included.
        var progEnd = 0;
        while (progEnd < line.Length && line[progEnd] != ' ' && line[progEnd] != '\t') progEnd++;
        args.Add(line[..progEnd]);
        return args.Concat(SplitRest(line[progEnd..])).ToList();
    }

    /* The tokens after argv[0]: the CRT argument rules as a qcount state machine
     * (qcount = mod-3 quote counter, 0 = outside; a pending backslash run flushes
     * verbatim everywhere except right before a quote, where it halves per the 2n/2n+1
     * law). Matches the oracle on the full differential corpus. */
    static IReadOnlyList<string> SplitRest(string line)
    {
        var args = new List<string>();
        var i = 0;
        var n = line.Length;
        while (i < n)
        {
            while (i < n && (line[i] == ' ' || line[i] == '\t')) i++; // delimiter run
            if (i >= n) break;
            var sb = new StringBuilder();
            var pending = new StringBuilder(); // backslash run awaiting its fate
            var qcount = 0;
            while (i < n)
            {
                var c = line[i];
                if (c == ' ' || c == '\t')
                {
                    if (qcount == 0) break;        // delimiter ends the token
                    sb.Append(pending); pending.Clear();
                    sb.Append(c);
                    i++;
                }
                else if (c == '\\')
                {
                    pending.Append('\\');
                    i++;
                }
                else if (c == '"')
                {
                    if (pending.Length % 2 == 0)
                    {
                        sb.Append(pending, 0, pending.Length / 2); // run halves; quote counts
                        qcount++;
                    }
                    else
                    {
                        sb.Append(pending, 0, pending.Length / 2); // 2n+1: n backslashes plus
                        sb.Append('"');                            // a literal quote that never
                    }                                              // touches the quoting state
                    pending.Clear();
                    i++;
                    while (i < n && line[i] == '"')                // consecutive-quote run:
                    {                                              // mod 3 - two more quotes
                        if (++qcount == 3) { sb.Append('"'); qcount = 0; } // collapse to one '"'
                        i++;
                    }
                    if (qcount == 2) qcount = 0;                   // a 3n+2 run closes
                }
                else
                {
                    sb.Append(pending); pending.Clear();
                    sb.Append(c);
                    i++;
                }
            }
            sb.Append(pending); // end of line: an unterminated run flushes verbatim
            args.Add(sb.ToString());
        }
        return args;
    }
}
