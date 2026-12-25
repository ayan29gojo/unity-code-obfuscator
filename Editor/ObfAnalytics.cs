// Code Obfuscator — what leaves the app (v5.1).
//
// Finds everything the project's own code hands to Firebase Analytics / Crashlytics (and Facebook, GameAnalytics,
// AppsFlyer, Mixpanel, Amplitude): event names, parameter names, user properties, the variables whose values are sent,
// and the classes / enums / scene objects whose NAME is sent (GetType().Name, nameof, enum.ToString(), gameObject.name).
//
// It starts at the known SDK calls and walks backwards: LogEvent(evt) inside Track(string evt, …) makes every
// Track("…") call an event call, a const makes its declaration one, a Dictionary its keys. Only string literals reached
// that way are rewritten, by position — PlayerPrefs.GetInt("level") is untouched however often "level" is a parameter.
//
// The rule that keeps the game working: a wrapper argument or const that is ALSO used for something else (a dictionary
// lookup, PlayerPrefs, another SDK) is left alone and listed for review. When in doubt, nothing is renamed.
//
// Pure text analysis on the worker thread, like ObfScanner. Offsets refer to the raw file text.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodeObfuscator
{
    public enum ObfNameRole { None, Event, Param, UserProperty, Value, Bag }

    /// One piece of a string literal (without quotes) that names something in analytics.
    public class ObfSpan { public int offset; public string text; public ObfNameRole role; public bool fragment; }

    public class ObfAnalyticsResult
    {
        public readonly Dictionary<string, List<ObfSpan>> spans = new Dictionary<string, List<ObfSpan>>(StringComparer.Ordinal);
        /// own class -> why its name is seen in analytics
        public readonly Dictionary<string, string> types = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly HashSet<string> enums = new HashSet<string>(StringComparer.Ordinal);
        public readonly HashSet<string> members = new HashSet<string>(StringComparer.Ordinal);      // variables whose value is sent
        public readonly HashSet<string> declared = new HashSet<string>(StringComparer.Ordinal);     // "Type name" declarations in own code
        public readonly Dictionary<string, int> nameofElsewhere = new Dictionary<string, int>(StringComparer.Ordinal);
        public readonly List<string[]> reviews = new List<string[]>();                              // text, path, note
        public bool objectNames, sceneNames, assetNames, crashlytics;
        public int calls;
    }

    public class ObfAnalytics
    {
        // ---------------- source model ----------------
        class Str { public int start, open, close; public bool interp; }            // start includes $ / @
        class TypeDecl { public string name, kind; public Src src; public int from, to; public List<string> bases = new List<string>(); }
        class Param { public string name, type; public bool optional, rest; }
        class Method { public string name; public Src src; public int namePos, from, to; public bool block, ctor; public TypeDecl owner; public List<Param> ps; }
        class Member { public string name; public Src src; public TypeDecl owner; public int pos; public bool inspector; public List<int[]> values = new List<int[]>(); }
        readonly HashSet<Member> _declKinds = new HashSet<Member>();   // consts and fields (not properties / methods)
        class Src { public string path, raw, code; public List<Str> strs = new List<Str>(); public List<TypeDecl> types = new List<TypeDecl>(); public List<Method> methods = new List<Method>(); }
        struct Occ { public Src src; public int pos; }

        readonly List<Src> _files = new List<Src>();
        readonly Dictionary<string, List<TypeDecl>> _types = new Dictionary<string, List<TypeDecl>>(StringComparer.Ordinal);
        readonly Dictionary<string, List<Method>> _methods = new Dictionary<string, List<Method>>(StringComparer.Ordinal);
        readonly Dictionary<string, List<Member>> _members = new Dictionary<string, List<Member>>(StringComparer.Ordinal);
        readonly Dictionary<string, List<Occ>> _occ = new Dictionary<string, List<Occ>>(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _varTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        readonly Dictionary<string, HashSet<string>> _related = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        readonly ObfAnalyticsResult _r = new ObfAnalyticsResult();
        readonly HashSet<string> _framework;
        readonly CancellationToken _ct;
        bool _firebase;

        static readonly HashSet<string> NotAType = new HashSet<string>(StringComparer.Ordinal)
        { "return","new","else","await","throw","in","case","yield","goto","is","as","out","ref","using","namespace","class","struct","interface","enum","record","where","not","and","or","public","private",
          "protected","internal","static","readonly","const","virtual","override","abstract","sealed","async","partial","extern","unsafe","params","this","select","from","orderby","get","set","delegate","operator","event" };
        static readonly HashSet<string> Control = new HashSet<string>(StringComparer.Ordinal)
        { "if","for","while","switch","foreach","using","lock","catch","fixed","when","return","typeof","nameof","sizeof","default","checked","unchecked","base","this","new","await","in" };
        static readonly HashSet<string> TextOps = new HashSet<string>(StringComparer.Ordinal)
        { "ToString","ToLower","ToUpper","ToLowerInvariant","ToUpperInvariant","Trim","TrimStart","TrimEnd","Replace","Substring","Length","PadLeft","PadRight","Normalize" };
        static readonly HashSet<string> TextTests = new HashSet<string>(StringComparer.Ordinal) { "StartsWith","EndsWith","Contains","Equals","IndexOf" };

        ObfAnalytics(HashSet<string> framework, CancellationToken ct) { _framework = framework ?? new HashSet<string>(); _ct = ct; }

        public static ObfAnalyticsResult Analyze(Dictionary<string, string> rawByPath, string[] userCalls, HashSet<string> framework, bool crashlyticsInstalled, CancellationToken ct)
        {
            var a = new ObfAnalytics(framework, ct);
            a._r.crashlytics = crashlyticsInstalled;
            foreach (var kv in rawByPath)
            {
                ct.ThrowIfCancellationRequested();
                string code = ObfCSharpText.CodeOnlyAligned(kv.Value);
                if (code == null || code.Length != kv.Value.Length) continue;
                a._files.Add(new Src { path = kv.Key, raw = kv.Value, code = code });
            }
            foreach (var f in a._files) { ct.ThrowIfCancellationRequested(); a.ReadStrings(f); a.ReadTypes(f); }
            a.LinkTypes();
            foreach (var f in a._files) { ct.ThrowIfCancellationRequested(); a.ReadMethods(f); a.ReadMembers(f); a.ReadIdentifiers(f); }
            a.FindSinks(userCalls);
            a.Drain();
            a.FindServerKeys();
            a.CountNameof();
            foreach (var l in a._r.spans.Values) l.Sort((x, y) => x.offset.CompareTo(y.offset));
            return a._r;
        }

        // ==========================================================================================
        //  lexical helpers (all on the aligned code: comments and string contents are blanks)
        // ==========================================================================================
        static bool Id(char c) => ObfCSharpText.IsIdentPart(c);
        static int Next(string s, int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; return i; }
        static int Prev(string s, int i) { while (i >= 0 && char.IsWhiteSpace(s[i])) i--; return i; }
        static string WordAt(string s, int i) { int j = i; while (j < s.Length && Id(s[j])) j++; return s.Substring(i, j - i); }
        static string WordBefore(string s, int endIncl) { int j = endIncl; while (j >= 0 && Id(s[j])) j--; return s.Substring(j + 1, endIncl - j); }

        static int EndOfString(string s, int quote, bool interp)
        {
            for (int i = quote + 1; i < s.Length; i++)
            {
                if (s[i] == '"') return i;
                if (interp && s[i] == '{') { i = Match(s, i); if (i < 0) return s.Length - 1; }
            }
            return s.Length - 1;
        }

        /// Offset of the bracket matching the one at i (strings skipped), or -1.
        static int Match(string s, int i)
        {
            int depth = 0;
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') { i = EndOfString(s, i, Interp(s, i)); continue; }
                if (c == '\'') { int e = s.IndexOf('\'', i + 1); if (e > 0 && e - i < 12) i = e; continue; }
                if (c == '(' || c == '[' || c == '{') depth++;
                else if (c == ')' || c == ']' || c == '}') { if (--depth == 0) return i; }
            }
            return -1;
        }
        static bool Interp(string s, int q) => q > 0 && (s[q - 1] == '$' || (q > 1 && s[q - 1] == '@' && s[q - 2] == '$'));

        /// Past a generic argument list starting at '<', or i when it is a comparison.
        static int SkipGeneric(string s, int i)
        {
            int depth = 0, j = i;
            for (; j < s.Length && j - i < 400; j++)
            {
                char c = s[j];
                if (c == '<') depth++;
                else if (c == '>') { if (--depth == 0) { j++; break; } }
                else if (!Id(c) && !char.IsWhiteSpace(c) && c != ',' && c != '.' && c != '?' && c != '[' && c != ']' && c != '(' && c != ')') return i;
            }
            if (depth != 0) return i;
            int n = Next(s, j);
            return n >= s.Length || "({[)>.,;".IndexOf(s[n]) >= 0 || Id(s[n]) ? j : i;
        }

        /// Splits [from, to) at top-level occurrences of sep.
        static List<int[]> Split(string s, int from, int to, char sep = ',')
        {
            var list = new List<int[]>(); int start = from;
            for (int i = from; i < to; i++)
            {
                char c = s[i];
                if (c == '"') { i = EndOfString(s, i, Interp(s, i)); continue; }
                if (c == '\'') { int e = s.IndexOf('\'', i + 1); if (e > 0 && e - i < 12) i = e; continue; }
                if (c == '(' || c == '[' || c == '{') { int e = Match(s, i); if (e < 0 || e >= to) break; i = e; continue; }
                if (c == '<') { int e = SkipGeneric(s, i); if (e > i) i = e - 1; continue; }
                if (c == sep) { list.Add(new[] { start, i }); start = i + 1; }
            }
            if (s.Substring(start, Math.Max(0, to - start)).Trim().Length > 0) list.Add(new[] { start, to });
            return list;
        }

        /// End (exclusive) of the expression starting at i: the ';' or unmatched closer / top-level comma.
        static int ExprEnd(string s, int i, bool stopAtComma)
        {
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') { i = EndOfString(s, i, Interp(s, i)); continue; }
                if (c == '\'') { int e = s.IndexOf('\'', i + 1); if (e > 0 && e - i < 12) i = e; continue; }
                if (c == '(' || c == '[' || c == '{') { int e = Match(s, i); if (e < 0) return i; i = e; continue; }
                if (c == '<') { int e = SkipGeneric(s, i); if (e > i) i = e - 1; continue; }
                if (c == ';' || c == ')' || c == ']' || c == '}' || (stopAtComma && c == ',')) return i;
            }
            return s.Length;
        }

        // ==========================================================================================
        //  source model
        // ==========================================================================================
        void ReadStrings(Src f)
        {
            string s = f.code;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\'') { int e = s.IndexOf('\'', i + 1); if (e > 0 && e - i < 12) i = e; continue; }
                if (s[i] != '"') continue;
                bool ip = Interp(s, i);
                int end = EndOfString(s, i, ip), st = i;
                while (st > 0 && (s[st - 1] == '$' || s[st - 1] == '@')) st--;
                f.strs.Add(new Str { start = st, open = i, close = end, interp = ip });
                if (!ip) { i = end; continue; }
                // strings inside the holes of an interpolated string
                for (int j = i + 1; j < end; j++)
                    if (s[j] == '"') { int e2 = EndOfString(s, j, Interp(s, j)); f.strs.Add(new Str { start = j, open = j, close = e2, interp = Interp(s, j) }); j = e2; }
                i = end;
            }
        }

        static readonly Regex TypeRe = new Regex(@"(?<![\w.])(class|struct|interface|enum|record)\s+([A-Za-z_]\w*)([^{;()]*)\{", RegexOptions.Compiled, TimeSpan.FromSeconds(5));

        void ReadTypes(Src f)
        {
            foreach (Match m in TypeRe.Matches(f.code))
            {
                int open = m.Index + m.Length - 1, end = Match(f.code, open);
                var t = new TypeDecl { kind = m.Groups[1].Value, name = m.Groups[2].Value, src = f, from = open, to = end < 0 ? f.code.Length : end };
                string tail = m.Groups[3].Value; int colon = tail.IndexOf(':');
                if (colon >= 0) foreach (Match b in Regex.Matches(Regex.Split(tail.Substring(colon + 1), @"\bwhere\b")[0], @"[A-Za-z_]\w*")) t.bases.Add(b.Value);
                f.types.Add(t);
                if (!_types.TryGetValue(t.name, out var l)) _types[t.name] = l = new List<TypeDecl>();
                l.Add(t);
            }
        }

        readonly Dictionary<string, HashSet<string>> _down = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void LinkTypes()
        {
            var up = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var kv in _types) { up[kv.Key] = new HashSet<string>(StringComparer.Ordinal); _down[kv.Key] = new HashSet<string>(StringComparer.Ordinal); }
            foreach (var kv in _types) foreach (var t in kv.Value) foreach (var b in t.bases) if (b != kv.Key && _types.ContainsKey(b)) { up[kv.Key].Add(b); _down[b].Add(kv.Key); }
            HashSet<string> Close(Dictionary<string, HashSet<string>> g, string n)
            {
                var set = new HashSet<string>(StringComparer.Ordinal) { n }; var q = new Queue<string>(set);
                while (q.Count > 0) foreach (var x in g[q.Dequeue()]) if (set.Add(x)) q.Enqueue(x);
                return set;
            }
            foreach (var n in _types.Keys.ToList()) { var r = Close(up, n); r.UnionWith(Close(_down, n)); _related[n] = r; }
            foreach (var n in _types.Keys.ToList()) _down[n] = new HashSet<string>(_down[n]);
        }
        bool Related(string a, string b) => a == b || (_related.TryGetValue(a, out var r) && r.Contains(b));
        IEnumerable<string> Descendants(string n)
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { n }; var q = new Queue<string>(set);
            while (q.Count > 0) if (_down.TryGetValue(q.Dequeue(), out var d)) foreach (var x in d) if (set.Add(x)) q.Enqueue(x);
            return set;
        }
        static TypeDecl TypeAt(Src f, int pos) { TypeDecl best = null; foreach (var t in f.types) if (t.from <= pos && pos <= t.to && (best == null || t.from > best.from)) best = t; return best; }
        static Method MethodAt(Src f, int pos) { Method best = null; foreach (var m in f.methods) if (m.from >= 0 && m.from <= pos && pos <= m.to && (best == null || m.from > best.from)) best = m; return best; }

        static readonly Regex CallRe = new Regex(@"(?<![\w.])([A-Za-z_]\w*)\s*(?:<[^<>()]*>)?\s*\(", RegexOptions.Compiled, TimeSpan.FromSeconds(5));

        void ReadMethods(Src f)
        {
            string s = f.code;
            foreach (Match m in CallRe.Matches(s))
            {
                string name = m.Groups[1].Value;
                if (Control.Contains(name)) continue;
                int p = Prev(s, m.Index - 1);
                if (p < 0 || !(Id(s[p]) || s[p] == '>' || s[p] == ']' || s[p] == '?')) continue;
                var owner = TypeAt(f, m.Index);
                if (owner == null) continue;
                string before = Id(s[p]) ? WordBefore(s, p) : "";
                bool ctor = name == owner.name && (before == "public" || before == "private" || before == "protected" || before == "internal");
                if (!ctor && NotAType.Contains(before)) continue;
                int open = m.Index + m.Length - 1, close = Match(s, open);
                if (close < 0) continue;
                var d = new Method { name = name, src = f, namePos = m.Index, owner = owner, ctor = ctor, from = -1, to = -1, ps = new List<Param>() };
                int n = Next(s, close + 1);
                if (n < s.Length && (s[n] == ':' && ctor || WordAt(s, n) == "where")) { int b = s.IndexOfAny(new[] { '{', ';' }, n); int ar = s.IndexOf("=>", n, StringComparison.Ordinal); n = ar >= 0 && (b < 0 || ar < b) ? ar : b < 0 ? s.Length : b; }
                if (n < s.Length && s[n] == '{') { d.block = true; d.from = n; d.to = Match(s, n); if (d.to < 0) d.to = owner.to; }
                else if (n + 1 < s.Length && s[n] == '=' && s[n + 1] == '>') { d.from = n + 2; d.to = ExprEnd(s, n + 2, false); }
                else if (n >= s.Length || s[n] != ';') continue;
                else if (before == "") { }
                foreach (var a in Split(s, open + 1, close))
                {
                    string t = Regex.Replace(s.Substring(a[0], a[1] - a[0]), @"\[[^\]]*\w[^\]]*\]", " ");
                    int eq = t.IndexOf('='); bool opt = eq >= 0; if (opt) t = t.Substring(0, eq);
                    t = t.Trim();
                    var nm = Regex.Match(t, @"([A-Za-z_]\w*)$");
                    d.ps.Add(new Param { name = nm.Value, type = t.Substring(0, t.Length - nm.Length).Trim(), optional = opt, rest = t.StartsWith("params ") });
                }
                f.methods.Add(d);
                if (!_methods.TryGetValue(name, out var l)) _methods[name] = l = new List<Method>();
                l.Add(d);
            }
        }

        static readonly Regex StringMemberRe = new Regex(@"(?<![\w.])string\s+([A-Za-z_]\w*)\s*(=(?![=>])|=>|\{|\()", RegexOptions.Compiled, TimeSpan.FromSeconds(5));

        /// Consts, fields, properties and parameterless-looking methods that yield a string, with the expressions they yield.
        void ReadMembers(Src f)
        {
            string s = f.code;
            foreach (Match m in StringMemberRe.Matches(s))
            {
                var owner = TypeAt(f, m.Index);
                if (owner == null || MethodAt(f, m.Index) != null) continue;   // locals are followed by name inside their method
                int after = m.Index + m.Length; string k = m.Groups[2].Value;
                int ls = s.LastIndexOfAny(new[] { ';', '{', '}' }, Math.Max(0, m.Index - 1)) + 1;
                string mods = s.Substring(ls, m.Index - ls);
                if (k == "=")
                {
                    int at = after, pos = m.Groups[1].Index; string name = m.Groups[1].Value;
                    while (true)     // const string A = "a", B = "b";
                    {
                        int end = ExprEnd(s, at, true);
                        var mem = AddMember(f, owner, name, pos);
                        mem.values.Add(new[] { at, end }); _declKinds.Add(mem);
                        bool fixedValue = mods.Contains("const") || mods.Contains("readonly") || mods.Contains("static");
                        mem.inspector = !fixedValue && (mods.Contains("public") || mods.Contains("SerializeField"));
                        if (end >= s.Length || s[end] != ',') break;
                        var nx = Regex.Match(s.Substring(end + 1, Math.Min(200, s.Length - end - 1)), @"^\s*([A-Za-z_]\w*)\s*=(?![=>])");
                        if (!nx.Success) break;
                        name = nx.Groups[1].Value; pos = end + 1 + nx.Groups[1].Index; at = end + 1 + nx.Length;
                    }
                    continue;
                }
                var md = AddMember(f, owner, m.Groups[1].Value, m.Groups[1].Index);
                if (k == "=>") { md.values.Add(new[] { after, ExprEnd(s, after, false) }); continue; }
                int open = after - 1, close = Match(s, open);
                if (close < 0) continue;
                if (k == "(")
                {
                    int n = Next(s, close + 1);
                    if (n + 1 < s.Length && s[n] == '=' && s[n + 1] == '>') { md.values.Add(new[] { n + 2, ExprEnd(s, n + 2, false) }); continue; }
                    if (n >= s.Length || s[n] != '{') continue;
                    open = n; close = Match(s, n); if (close < 0) continue;
                }
                foreach (Match r in Regex.Matches(s.Substring(open, close - open), @"\breturn\b|\bget\s*=>")) { int at = open + r.Index + r.Length; md.values.Add(new[] { at, ExprEnd(s, at, false) }); }
                int e2 = Next(s, close + 1);
                if (k == "{" && e2 < s.Length && s[e2] == '=' && s[e2 + 1] != '>') md.values.Add(new[] { e2 + 1, ExprEnd(s, e2 + 1, false) });
            }
        }

        Member AddMember(Src f, TypeDecl owner, string name, int pos)
        {
            var m = new Member { src = f, owner = owner, name = name, pos = pos };
            if (!_members.TryGetValue(name, out var l)) _members[name] = l = new List<Member>();
            l.Add(m); return m;
        }

        void ReadIdentifiers(Src f)
        {
            string s = f.code; string prev = null; int prevEnd = -1;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!ObfCSharpText.IsIdentStart(c)) { if (char.IsDigit(c)) while (i + 1 < s.Length && Id(s[i + 1])) i++; continue; }
                string w = WordAt(s, i);
                if (!_occ.TryGetValue(w, out var l)) _occ[w] = l = new List<Occ>();
                l.Add(new Occ { src = f, pos = i });
                if (w == "FirebaseAnalytics" || w == "Firebase") _firebase = true;
                if (w == "Crashlytics" || w == "FirebaseCrashlytics") _r.crashlytics = true;
                // "Type name" with only type punctuation in between
                if (prev != null && !NotAType.Contains(prev) && !Control.Contains(prev) && !NotAType.Contains(w))
                {
                    string gap = s.Substring(prevEnd, i - prevEnd);
                    if (gap.Length > 0 && char.IsWhiteSpace(gap[gap.Length - 1]) && gap.Trim().All(g => "[],?<>".IndexOf(g) >= 0 || char.IsWhiteSpace(g)) && gap.Trim() != "," && !gap.Trim().StartsWith("<"))
                    {
                        int n = Next(s, i + w.Length);
                        bool decl = n < s.Length && ("=;,)({:".IndexOf(s[n]) >= 0 && !(s[n] == '=' && n + 1 < s.Length && s[n + 1] == '=') || WordAt(s, n) == "in");
                        if (decl)
                        {
                            _r.declared.Add(w);
                            if (_types.ContainsKey(prev)) { if (!_varTypes.TryGetValue(w, out var vt)) _varTypes[w] = vt = new HashSet<string>(StringComparer.Ordinal); vt.Add(prev); }
                        }
                    }
                }
                i += w.Length - 1; prev = w; prevEnd = i + 1;
            }
        }

        // ==========================================================================================
        //  sinks: the calls that hand something to an analytics SDK
        // ==========================================================================================
        class Job { public Src src; public int from, to; public ObfNameRole role; }
        readonly Queue<Job> _jobs = new Queue<Job>();
        readonly HashSet<string> _seenJobs = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, ObfNameRole> _roles = new Dictionary<string, ObfNameRole>(StringComparer.Ordinal);   // Key(method, index) -> role
        readonly HashSet<string> _sinkArgs = new HashSet<string>(StringComparer.Ordinal);                                 // "file|start" of every argument that goes to analytics
        readonly HashSet<string> _bags = new HashSet<string>(StringComparer.Ordinal);                                     // names of dictionaries that go to analytics
        readonly List<KeyValuePair<Member, ObfNameRole>> _memberQueue = new List<KeyValuePair<Member, ObfNameRole>>();
        readonly HashSet<string> _memberSeen = new HashSet<string>(StringComparer.Ordinal);

        void Enqueue(Src f, int[] span, ObfNameRole role)
        {
            if (role == ObfNameRole.None || span[1] <= span[0]) return;
            int from = Next(f.code, span[0]);
            _sinkArgs.Add(f.path + "|" + from);
            if (_seenJobs.Add(f.path + "|" + from + "|" + role)) _jobs.Enqueue(new Job { src = f, from = from, to = span[1], role = role });
        }

        /// The arguments of the call whose name starts at pos (name: labels stripped into labels), or null.
        static List<int[]> Args(string s, int pos, out List<string> labels)
        {
            labels = null;
            int i = pos; while (i < s.Length && Id(s[i])) i++;
            i = Next(s, i);
            if (i < s.Length && s[i] == '<') { int g = SkipGeneric(s, i); if (g == i) return null; i = Next(s, g); }
            if (i >= s.Length || s[i] != '(') return null;
            int close = Match(s, i); if (close < 0) return null;
            var args = Split(s, i + 1, close); labels = new List<string>();
            foreach (var a in args)
            {
                int st = Next(s, a[0]); string w = st < a[1] && ObfCSharpText.IsIdentStart(s[st]) ? WordAt(s, st) : "";
                int c = Next(s, st + w.Length);
                if (w.Length > 0 && c < a[1] && s[c] == ':' && (c + 1 >= s.Length || s[c + 1] != ':')) { labels.Add(w); a[0] = c + 1; } else labels.Add(null);
            }
            return args;
        }

        /// The text before ".Name(" — "Foo.Instance" — or "" for an unqualified call.
        static string Receiver(string s, int pos)
        {
            int p = Prev(s, pos - 1);
            if (p < 0 || s[p] != '.') return "";
            int end = p; p--;
            if (p >= 0 && (s[p] == '?' || s[p] == '!')) p--;
            while (p >= 0)
            {
                p = Prev(s, p);
                if (p < 0) break;
                if (s[p] == ')' || s[p] == ']' || s[p] == '>')
                {
                    char close = s[p], open = close == ')' ? '(' : close == ']' ? '[' : '<'; int d = 0;
                    for (; p >= 0; p--) { if (s[p] == close) d++; else if (s[p] == open && --d == 0) break; }
                    p--; continue;
                }
                if (!Id(s[p])) break;
                while (p >= 0 && Id(s[p])) p--;
                int q = Prev(s, p);
                if (q >= 0 && s[q] == '.') { p = q - 1; if (p >= 0 && (s[p] == '?' || s[p] == '!')) p--; continue; }
                break;
            }
            return s.Substring(p + 1, end - p - 1).Trim();
        }

        const string k_Any = "*";
        /// name, receiver ("*": any, unless the project declares a method of that name itself), roles
        static readonly string[][] BuiltIn =
        {
            new[] { "LogEvent", k_Any, "event,bag,bag,bag,bag,bag,bag,bag,bag,bag" },
            new[] { "SetUserProperty", k_Any, "property,value" }, new[] { "SetUserId", k_Any, "value" }, new[] { "SetCurrentScreen", k_Any, "value,value" },
            new[] { "SetCustomKey", k_Any, "param,value" }, new[] { "LogAppEvent", k_Any, "event,value,bag" },
            new[] { "NewDesignEvent", k_Any, "event,value" }, new[] { "NewProgressionEvent", k_Any, "none,event,event,event,value" },
            new[] { "CustomEvent", "Analytics", "event,bag" }, new[] { "sendEvent", "AppsFlyer", "event,bag" },
            new[] { "Track", "Mixpanel", "event,bag" }, new[] { "logEvent", "Amplitude", "event,bag" },
        };

        static ObfNameRole Role(string s)
        {
            switch (s.Trim().ToLowerInvariant())
            {
                case "event": return ObfNameRole.Event; case "param": case "key": return ObfNameRole.Param; case "property": return ObfNameRole.UserProperty;
                case "value": return ObfNameRole.Value; case "bag": case "params": return ObfNameRole.Bag; default: return ObfNameRole.None;
            }
        }

        void FindSinks(string[] userCalls)
        {
            var specs = new List<string[]>(BuiltIn);
            foreach (var u in userCalls ?? new string[0])
            {
                var m = Regex.Match(u.Trim(), @"^(?:([\w.]+)\.)?([A-Za-z_]\w*)\s*(?:\(([^)]*)\))?$");
                if (!m.Success) { _r.reviews.Add(new[] { u, "", "analytics call rule not understood — use Track or Tracker.Track(event, param, value)" }); continue; }
                specs.Add(new[] { m.Groups[2].Value, m.Groups[1].Success ? m.Groups[1].Value : "", m.Groups[3].Success ? m.Groups[3].Value : "event,bag,bag,bag" });
            }
            foreach (var sp in specs)
            {
                if (!_occ.TryGetValue(sp[0], out var occ)) continue;
                bool own = _methods.ContainsKey(sp[0]);
                var roles = sp[2].Split(',').Select(Role).ToArray();
                foreach (var o in occ)
                {
                    string rc = Receiver(o.src.code, o.pos);
                    if (sp[1] == k_Any) { if (own && rc.IndexOf("Firebase", StringComparison.Ordinal) < 0 && rc != "FB" && rc != "Crashlytics" && rc != "GameAnalytics") continue; }
                    else if (sp[1].Length > 0 && rc != sp[1] && !rc.EndsWith("." + sp[1]) && !rc.StartsWith(sp[1] + ".")) continue;
                    if (o.src.methods.Any(m => m.namePos == o.pos)) continue;
                    var args = Args(o.src.code, o.pos, out _);
                    if (args == null || args.Count == 0) continue;
                    _r.calls++;
                    MarkSender(o.src, o.pos);
                    bool pair = sp[0] == "LogEvent" && args.Count == 3 && !o.src.code.Substring(args[1][0], args[1][1] - args[1][0]).Contains("new ");   // LogEvent(name, parameterName, value)
                    for (int i = 0; i < args.Count && i < roles.Length; i++)
                        Enqueue(o.src, args[i], pair && i == 1 ? ObfNameRole.Param : pair && i == 2 ? ObfNameRole.Value : roles[i]);
                }
            }
            if (_firebase && !_types.ContainsKey("Parameter") && _occ.TryGetValue("Parameter", out var ps))
                foreach (var o in ps)
                {
                    var args = Args(o.src.code, o.pos, out _);
                    if (args == null || args.Count != 2 || !IsNew(o.src.code, o.pos)) continue;
                    Enqueue(o.src, args[0], ObfNameRole.Param); Enqueue(o.src, args[1], ObfNameRole.Value);
                }
        }

        /// new Foo( / new A.B.Foo(
        static bool IsNew(string s, int pos)
        {
            int p = pos - 1;
            while (true)
            {
                p = Prev(s, p);
                if (p < 0) return false;
                if (s[p] == '.') { p = Prev(s, p - 1); while (p >= 0 && Id(s[p])) p--; continue; }
                return Id(s[p]) && WordBefore(s, p) == "new";
            }
        }

        void MarkSender(Src f, int pos)
        {
            foreach (var t in f.types) if (t.from <= pos && pos <= t.to) MarkType(t.name, "sends analytics events");
        }
        void MarkType(string name, string why) { if (name != null && _types.ContainsKey(name) && !_r.types.ContainsKey(name)) _r.types[name] = why; }
        void MarkFamily(string name, string why) { if (name != null) foreach (var d in Descendants(name)) MarkType(d, why); }

        void Drain()
        {
            while (true)
            {
                while (_jobs.Count > 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    var j = _jobs.Dequeue();
                    bool ok = Walk(j.src, j.from, j.to, j.role, 0);
                    if (!ok && (j.role == ObfNameRole.Event || j.role == ObfNameRole.UserProperty))
                        Review(j.src.raw.Substring(j.from, Math.Min(80, j.to - j.from)).Trim(), j.src.path, "name computed at runtime — it reaches analytics as it is; check it by hand");
                }
                if (_memberQueue.Count == 0) return;
                // consts last: by now every wrapper and dictionary that may legitimately consume them is known
                var batch = _memberQueue.ToList(); _memberQueue.Clear();
                foreach (var kv in batch)
                {
                    var m = kv.Key; string why = null;
                    foreach (var o in Uses(m)) { why = ForeignUse(o.src, o.pos, m.name, kv.Value, true, 0); if (why != null) break; }
                    if (why != null) { Review(m.owner.name + "." + m.name, m.src.path, "also used outside analytics (" + why + ") — value kept"); continue; }
                    if (_declKinds.Contains(m)) _r.members.Add(m.name);      // the constant itself: AnalyticsEvents.LevelComplete
                    if (m.inspector) Review(m.owner.name + "." + m.name, m.src.path, "set in the inspector — values stored in scenes / prefabs keep their text");
                    else foreach (var v in m.values) Walk(m.src, v[0], v[1], kv.Value, 0);
                }
            }
        }

        void Review(string text, string path, string note) { if (!_r.reviews.Any(r => r[0] == text && r[1] == path)) _r.reviews.Add(new[] { text, path, note }); }

        // ==========================================================================================
        //  walking an expression that ends up in analytics
        // ==========================================================================================
        class Seg { public string name; public int pos; public int[] args; }

        /// Returns true when the origin of the name was found (literal, const, wrapper argument, enum, class name …).
        bool Walk(Src f, int from, int to, ObfNameRole role, int depth)
        {
            if (depth > 8) return false;
            string s = f.code; bool found = false;
            // cond ? a : b — the condition is not part of the name
            int q = TopLevelQuestion(s, from, to); if (q >= 0) from = q + 1;
            bool intCast = false;
            for (int i = from; i < to; i++)
            {
                char c = s[i];
                if (c == '"')
                {
                    var str = f.strs.FirstOrDefault(x => x.open == i); if (str == null) return found;
                    found |= Literal(f, str, from, to, role, depth); i = str.close; continue;
                }
                if (c == '(')
                {
                    int e = Match(s, i); if (e < 0 || e > to) return found;
                    string inner = s.Substring(i + 1, e - i - 1).Trim();
                    if (Regex.IsMatch(inner, @"^(int|long|short|byte|float|double|uint|ulong)$")) intCast = true;
                    else if (!Regex.IsMatch(inner, @"^(string|object)$")) found |= Walk(f, i + 1, e, role, depth + 1);
                    i = e; continue;
                }
                if (c == '[' || c == '{') { int e = Match(s, i); if (e < 0) return found; i = e; continue; }
                if (!ObfCSharpText.IsIdentStart(c)) { if (char.IsDigit(c)) while (i + 1 < to && Id(s[i + 1])) i++; continue; }
                var chain = Chain(s, ref i, to); i--;
                if (chain[0].name == "new") { if (role == ObfNameRole.Bag) found |= Initializer(f, chain[0].pos, to, depth); return found; }
                found |= Origin(f, chain, role, intCast, depth); intCast = false;
            }
            return found;
        }

        static int TopLevelQuestion(string s, int from, int to)
        {
            for (int i = from; i < to; i++)
            {
                char c = s[i];
                if (c == '"') { i = EndOfString(s, i, Interp(s, i)); continue; }
                if (c == '(' || c == '[' || c == '{') { int e = Match(s, i); if (e < 0) return -1; i = e; continue; }
                if (c != '?') continue;
                if (i + 1 < to && (s[i + 1] == '.' || s[i + 1] == '?' || s[i + 1] == '[')) { i++; continue; }
                return i;
            }
            return -1;
        }

        static List<Seg> Chain(string s, ref int i, int to)
        {
            var list = new List<Seg>();
            while (i < to && ObfCSharpText.IsIdentStart(s[i]))
            {
                var g = new Seg { name = WordAt(s, i), pos = i }; i += g.name.Length; list.Add(g);
                int n = Next(s, i);
                if (n < to && s[n] == '<') { int e = SkipGeneric(s, n); if (e > n) { i = e; n = Next(s, i); } }
                if (n < to && s[n] == '(') { int e = Match(s, n); if (e < 0) return list; g.args = new[] { n + 1, e }; i = e + 1; n = Next(s, i); }
                while (n < to && s[n] == '[') { int e = Match(s, n); if (e < 0) return list; i = e + 1; n = Next(s, i); }
                if (n < to && (s[n] == '?' || s[n] == '!') && n + 1 < to && s[n + 1] == '.') n++;
                if (n < to && s[n] == '.') { n = Next(s, n + 1); if (n < to && ObfCSharpText.IsIdentStart(s[n])) { i = n; continue; } }
                break;
            }
            return list;
        }

        bool Literal(Src f, Str str, int from, int to, ObfNameRole role, int depth)
        {
            string s = f.code;
            int p = Prev(s, str.start - 1), n = Next(s, str.close + 1);
            if (p > from && s[p] == '=' && (s[p - 1] == '=' || s[p - 1] == '!')) return true;                         // a comparison, not the name
            if (n + 1 < to && (s[n] == '=' || s[n] == '!') && s[n + 1] == '=') return true;
            bool concat = (p >= from && s[p] == '+') || (n < to && s[n] == '+');
            if (!str.interp) { AddSpan(f, str.open + 1, str.close, role, concat); return true; }
            int seg = str.open + 1;
            bool holes = false; for (int i = seg; i < str.close; i++) if (s[i] == '{') { holes = true; break; }
            for (int i = seg; i <= str.close; i++)
            {
                if (i < str.close && s[i] != '{') continue;
                AddSpan(f, seg, i, role, concat || holes);
                if (i >= str.close) break;
                int e = Match(s, i); if (e < 0) break;
                int fe = e; foreach (var part in Split(s, i + 1, e, ':').Take(1)) fe = part[1];                        // {n:D2}
                Walk(f, i + 1, fe, role == ObfNameRole.Value ? role : ObfNameRole.Value, depth + 1);
                i = e; seg = e + 1;
            }
            return true;
        }

        static readonly Regex NameRe = new Regex(@"^(?:[A-Za-z0-9 _:.\-]|\{\d+[^{}]*\})+$", RegexOptions.Compiled);

        void AddSpan(Src f, int from, int to, ObfNameRole role, bool fragment)
        {
            if (to <= from) return;
            string t = f.raw.Substring(from, to - from);
            if (role == ObfNameRole.Value || role == ObfNameRole.Bag)
            {
                foreach (Match m in Regex.Matches(t, @"[A-Z][A-Za-z0-9_]+")) MarkType(m.Value, "class name is sent as a value");
                return;
            }
            if (t.Length > 100 || !NameRe.IsMatch(t) || !Regex.IsMatch(t, @"[A-Za-z]{2}")) return;
            if (!_r.spans.TryGetValue(f.path, out var l)) _r.spans[f.path] = l = new List<ObfSpan>();
            if (l.Any(x => x.offset == from)) return;
            l.Add(new ObfSpan { offset = from, text = t, role = role, fragment = fragment || t.IndexOf('{') >= 0 });
        }

        bool Origin(Src f, List<Seg> chain, ObfNameRole role, bool intCast, int depth)
        {
            // names of code elements turned into text
            var last = chain[chain.Count - 1];
            if (chain[0].name == "nameof" && chain[0].args != null)
            {
                string id = Regex.Match(f.code.Substring(chain[0].args[0], chain[0].args[1] - chain[0].args[0]), @"([A-Za-z_]\w*)\s*$").Groups[1].Value;
                _nameofSent.Add(f.path + "|" + chain[0].pos);
                if (_types.ContainsKey(id)) MarkType(id, "nameof(" + id + ") is sent"); else _r.members.Add(id);
                return true;
            }
            if (chain[0].name == "typeof" && chain[0].args != null)
            {
                string id = Regex.Match(f.code.Substring(chain[0].args[0], chain[0].args[1] - chain[0].args[0]), @"([A-Za-z_]\w*)\s*$").Groups[1].Value;
                if (_types.ContainsKey(id)) MarkType(id, "typeof(" + id + ").Name is sent"); else MarkAllTypes("typeof(" + id + ").Name is sent from generic code");
                return true;
            }
            int gt = chain.FindIndex(x => x.name == "GetType" && x.args != null);
            if (gt == 0 || (gt == 1 && chain[0].name == "this")) { MarkFamily(TypeAt(f, last.pos)?.name, "GetType().Name is sent"); return true; }
            if (gt > 0)
            {
                if (_varTypes.TryGetValue(chain[gt - 1].name, out var vt)) foreach (var t in vt) MarkFamily(t, "GetType().Name is sent");
                else MarkAllTypes("GetType().Name of an unknown type is sent");
                return true;
            }
            if ((chain[0].name == "string" || chain[0].name == "String") && chain.Count > 1 && chain[1].args != null)
            {
                bool any = false;
                foreach (var a in Split(f.code, chain[1].args[0], chain[1].args[1])) any |= Walk(f, a[0], a[1], any && role != ObfNameRole.Value ? ObfNameRole.Value : role, depth + 1);
                return any;
            }

            int k = chain.Count - 1; while (k > 0 && TextOps.Contains(chain[k].name)) k--;
            var g = chain[k]; string name = g.name, qual = k > 0 ? chain[k - 1].name : null;
            var method = MethodAt(f, g.pos);

            // wrapper argument / lambda or loop variable / local
            if (k == 0 && g.args == null && method != null)
            {
                for (var m = method; m != null; m = m.src.methods.Where(x => x.from >= 0 && x.from < m.from && x.to >= m.to).OrderByDescending(x => x.from).FirstOrDefault())
                {
                    int ix = m.ps.FindIndex(p => p.name == name);
                    if (ix < 0) continue;
                    if (role == ObfNameRole.Value) { foreach (var e in EnumsOf(name)) if (!intCast && m.ps[ix].type.EndsWith(e)) _r.enums.Add(e); _r.members.Add(name); }
                    else if (EnumsOf(name).Any(e => m.ps[ix].type.EndsWith(e))) { foreach (var e in EnumsOf(name)) _r.enums.Add(e); return true; }
                    Wrapper(m, ix, role);
                    return true;
                }
                if (Local(f, method, name, g.pos, role, depth)) { if (role == ObfNameRole.Value) _r.members.Add(name); return true; }
            }
            // kv.Key / kv.Value of a dictionary that is copied into parameters
            if (name == "Key" && qual != null && method != null)
            {
                string body = f.code.Substring(method.from, method.to - method.from);
                var src = Regex.Match(body, @"\bforeach\s*\(\s*[\w<>,.\s\[\]?]+?\s+" + qual + @"\s+in\s+([\w.]+)|([\w.]+)\s*\.\s*Select\s*\(\s*" + qual + @"\s*=>");
                if (!src.Success) return false;
                var grp = src.Groups[1].Success ? src.Groups[1] : src.Groups[2];
                return Walk(f, method.from + grp.Index, method.from + grp.Index + grp.Length, ObfNameRole.Bag, depth + 1);
            }
            // enum value turned into text
            if (qual != null && _types.TryGetValue(qual, out var qt) && qt[0].kind == "enum") { if (!intCast) _r.enums.Add(qual); return true; }
            if (role != ObfNameRole.Bag && !intCast && g.args == null)
            {
                var en = EnumsOf(name).ToList();
                if (en.Count > 0) { foreach (var e in en) _r.enums.Add(e); if (role == ObfNameRole.Value) _r.members.Add(name); return true; }
            }
            // Unity object names
            if (name == "name" && g.args == null)
            {
                string rc = qual == null ? "" : chain[k - 1].name;
                if (rc.IndexOf("scene", StringComparison.OrdinalIgnoreCase) >= 0) _r.sceneNames = true;
                else { _r.objectNames = true; if (qual != null && rc != "gameObject" && rc != "transform") _r.assetNames = true; }
                return true;
            }
            if (role == ObfNameRole.Value)
            {
                foreach (var x in chain.Take(k + 1)) if (!_types.ContainsKey(x.name) && x.name != "Instance" && x.name.Length > 2) _r.members.Add(x.name);
            }
            if (role == ObfNameRole.Bag)
            {
                if (g.args != null && _methods.TryGetValue(name, out var ms))         // BuildParams()
                {
                    bool any = false;
                    foreach (var m in ms.Where(m => m.from >= 0 && Reaches(f, g.pos, m)))
                        if (!m.block) any |= Walk(m.src, m.from, m.to, role, depth + 1);
                        else foreach (Match r in Regex.Matches(m.src.code.Substring(m.from, m.to - m.from), @"\breturn\b")) { int at = m.from + r.Index + 6; any |= Walk(m.src, at, ExprEnd(m.src.code, at, false), role, depth + 1); }
                    return any;
                }
                var t = TypeAt(f, g.pos); return t != null && FillBag(f, t.from, t.to, name, depth);   // a field
            }
            // const / static / property / method that yields the string
            if (!_members.TryGetValue(name, out var mem)) return role == ObfNameRole.Value;
            var here = TypeAt(f, g.pos)?.name; var hits = mem.Where(m => qual != null && _types.ContainsKey(qual) ? m.owner.name == qual : here != null && Related(m.owner.name, here)).ToList();
            if (hits.Count == 0) hits = mem;
            foreach (var m in hits) if (_memberSeen.Add(m.src.path + "|" + m.pos + "|" + role)) _memberQueue.Add(new KeyValuePair<Member, ObfNameRole>(m, role));
            return true;
        }
        readonly HashSet<string> _nameofSent = new HashSet<string>(StringComparer.Ordinal);

        IEnumerable<string> EnumsOf(string variable) =>
            _varTypes.TryGetValue(variable, out var vt) ? vt.Where(t => _types[t][0].kind == "enum") : Enumerable.Empty<string>();

        void MarkAllTypes(string why) { foreach (var t in _types.Keys) MarkType(t, why); }

        /// Follows a local variable: every value assigned to it, or — for a dictionary — everything put into it.
        bool Local(Src f, Method m, string name, int usePos, ObfNameRole role, int depth)
        {
            if (role == ObfNameRole.Bag) return FillBag(f, m.from, m.to, name, depth);
            bool any = false;
            foreach (Match a in Regex.Matches(f.code.Substring(m.from, m.to - m.from), @"(?<![\w.])" + name + @"\s*=(?![=>])"))
            {
                int at = m.from + a.Index + a.Length;
                if (at <= usePos && usePos <= ExprEnd(f.code, at, true)) continue;      // evt = evt.ToLower()
                if (!any && role != ObfNameRole.Value)
                    foreach (Match u in Regex.Matches(f.code.Substring(m.from, m.to - m.from), @"(?<![\w.])" + name + @"\b"))
                    {
                        string why = ForeignUse(f, m.from + u.Index, name, role, false, depth);
                        if (why != null) { Review(name + " in " + m.name + "()", f.path, "also used outside analytics (" + why + ") — value kept"); return true; }
                    }
                any = true;
                Walk(f, at, ExprEnd(f.code, at, true), role, depth + 1);
            }
            return any;
        }

        bool FillBag(Src f, int from, int to, string name, int depth)
        {
            string body = f.code.Substring(from, to - from); bool any = false;
            _bags.Add(f.path + "|" + name);
            foreach (Match a in Regex.Matches(body, @"(?<![\w.])" + name + @"\s*=\s*(?=new\b)")) { any = true; Initializer(f, from + a.Index + a.Length, ExprEnd(f.code, from + a.Index + a.Length, false), depth); }
            foreach (Match a in Regex.Matches(body, @"(?<![\w.])" + name + @"\s*\.\s*(Add|TryAdd)\s*\("))
            {
                any = true; var args = Args(f.code, from + a.Groups[1].Index, out _);
                if (args != null && args.Count == 2) { Enqueue(f, args[0], ObfNameRole.Param); Enqueue(f, args[1], ObfNameRole.Value); }
            }
            foreach (Match a in Regex.Matches(body, @"(?<![\w.])" + name + @"\s*\["))
            {
                int open = from + a.Index + a.Length - 1, close = Match(f.code, open); if (close < 0) continue;
                any = true; Enqueue(f, new[] { open + 1, close }, ObfNameRole.Param);
                int n = Next(f.code, close + 1);
                if (n + 1 < f.code.Length && f.code[n] == '=' && f.code[n + 1] != '=') Enqueue(f, new[] { n + 1, ExprEnd(f.code, n + 1, true) }, ObfNameRole.Value);
            }
            return any;
        }

        /// new Dictionary<…> { { "k", v }, ["k"] = v } / new[] { new Parameter(…) } (those are sinks of their own)
        bool Initializer(Src f, int from, int to, int depth)
        {
            string s = f.code; int i = from;
            for (; i < to; i++)
            {
                if (s[i] == '(' || s[i] == '[') { i = Match(s, i); if (i < 0) return false; continue; }
                if (s[i] == '{') break;
            }
            if (i >= to) return true;
            int end = Match(s, i); if (end < 0) return false;
            foreach (var el in Split(s, i + 1, end))
            {
                int st = Next(s, el[0]); if (st >= el[1]) continue;
                int e = s[st] == '{' || s[st] == '[' ? Match(s, st) : -1;
                if (e < 0) continue;
                var parts = Split(s, st + 1, e);
                if (parts.Count > 0) Enqueue(f, parts[0], ObfNameRole.Param);
                if (s[st] == '{') { if (parts.Count > 1) Enqueue(f, parts[1], ObfNameRole.Value); }
                else { int eq = Next(s, e + 1); if (eq < el[1] && s[eq] == '=') Enqueue(f, new[] { eq + 1, el[1] }, ObfNameRole.Value); }
            }
            return true;
        }

        // ==========================================================================================
        //  wrappers
        // ==========================================================================================
        static string Key(Method m, int ix) => m.src.path + "|" + m.namePos + "|" + ix;

        /// Argument ix of the project's own method m goes to analytics: so does whatever its callers pass there.
        void Wrapper(Method m, int ix, ObfNameRole role)
        {
            string key = Key(m, ix);
            if (_roles.TryGetValue(key, out var had) && (had == role || role == ObfNameRole.Value)) return;
            _roles[key] = role;
            if (role != ObfNameRole.Value)
            {
                MarkSender(m.src, m.namePos);
                if (role != ObfNameRole.Bag)
                    foreach (Match u in Regex.Matches(m.src.code.Substring(m.from, m.to - m.from), @"(?<![\w.])" + m.ps[ix].name + @"\b"))
                    {
                        string why = ForeignUse(m.src, m.from + u.Index, m.ps[ix].name, role, false, 0);
                        if (why == null) continue;
                        _roles[key] = ObfNameRole.None;
                        Review(m.owner.name + "." + m.name + "(" + m.ps[ix].name + ")", m.src.path, "passes its argument to analytics but also uses it elsewhere (" + why + ") — strings given to it are kept");
                        return;
                    }
            }
            if (!_occ.TryGetValue(m.name, out var occ)) return;
            foreach (var o in occ)
            {
                if (!Reaches(o.src, o.pos, m) && !(m.ctor && IsNew(o.src.code, o.pos))) continue;
                var args = Args(o.src.code, o.pos, out var labels);
                if (args == null || !Fits(m, args.Count)) continue;
                int at = labels.IndexOf(m.ps[ix].name);
                if (at < 0) at = ix < args.Count && labels[ix] == null ? ix : -1;
                if (at < 0) continue;
                if (role != ObfNameRole.Value) MarkSender(o.src, o.pos);
                Enqueue(o.src, args[at], role);
                if (m.ps[ix].rest) for (int j = at + 1; j < args.Count; j++) Enqueue(o.src, args[j], role);
            }
        }

        static bool Fits(Method m, int n) => n <= m.ps.Count && n >= m.ps.Count(p => !p.optional && !p.rest) || (n > m.ps.Count && m.ps.Count > 0 && m.ps[m.ps.Count - 1].rest);

        /// Does the call at pos mean method m? list.Add("x") must not be mistaken for Analytics.Add(string evt).
        bool Reaches(Src f, int pos, Method m)
        {
            if (f.methods.Any(d => d.namePos == pos)) return false;
            string rc = Receiver(f.code, pos);
            if (IsNew(f.code, pos)) return false;
            if (rc.Length == 0 || rc == "this" || rc == "base")
                return f.types.Any(t => t.from <= pos && pos <= t.to && Related(t.name, m.owner.name)) || Regex.IsMatch(f.code, @"using\s+static\s+[\w.]*\b" + m.owner.name + @"\s*;");
            var ids = Regex.Matches(rc, @"[A-Za-z_]\w*").Cast<Match>().Select(x => x.Value).ToList();
            if (ids.Count > 0 && ids.Any(x => _types.ContainsKey(x) && Related(x, m.owner.name))) return true;
            if (ids.Count > 0 && _varTypes.TryGetValue(ids[ids.Count - 1], out var vt)) return vt.Any(t => Related(t, m.owner.name));
            return !_framework.Contains(m.name) && _methods[m.name].All(x => Related(x.owner.name, m.owner.name));   // unique name
        }

        // ==========================================================================================
        //  is a name also used for something other than analytics?
        // ==========================================================================================
        IEnumerable<Occ> Uses(Member m)
        {
            if (!_occ.TryGetValue(m.name, out var occ)) yield break;
            bool single = _members[m.name].Count == 1;
            foreach (var o in occ)
            {
                if (o.src == m.src && o.pos == m.pos) continue;
                string rc = Receiver(o.src.code, o.pos);
                string q = rc.Length == 0 ? null : Regex.Match(rc, @"([A-Za-z_]\w*)\W*$").Groups[1].Value;
                if (q == null || q == "this" || q == "base") { if (single || o.src.types.Any(t => t.from <= o.pos && o.pos <= t.to && Related(t.name, m.owner.name))) yield return o; }
                else if (single || q == m.owner.name || (_varTypes.TryGetValue(q, out var vt) && vt.Any(t => Related(t, m.owner.name)))) yield return o;
            }
        }

        /// null when the use at pos is part of the analytics flow or harmless (null check, log line, queueing), else a short reason.
        string ForeignUse(Src f, int pos, string name, ObfNameRole role, bool member, int depth)
        {
            if (depth > 6) return "too deeply nested to follow";
            string s = f.code; int end = pos + name.Length, start = pos;
            if (f.methods.Any(m => m.namePos == pos)) return null;                                   // a declaration (override)
            int p = Prev(s, pos - 1), n = Next(s, end);
            if (member) { string rc = Receiver(s, pos); if (rc.Length > 0) { start = s.LastIndexOf(rc, p, StringComparison.Ordinal); p = Prev(s, start - 1); } }
            else if (p >= 0 && s[p] == '.') return null;                                              // x.name — someone else's member
            char nc = n < s.Length ? s[n] : ' ', nn = n + 1 < s.Length ? s[n + 1] : ' ';
            if (p >= 0 && Id(s[p]) && !NotAType.Contains(WordBefore(s, p)) || (p >= 0 && (s[p] == '>' && s[Math.Max(0, p - 1)] != '='))) return null;   // "string name" — its declaration
            if (nc == ':' && nn != ':' && (s[p] == '(' || s[p] == ',')) return null;                 // label of a named argument
            if (nc == '=' && nn != '=' && nn != '>') return null;                                    // assignment to it
            // comparisons: the other side is the same kind of name
            if ((nc == '=' || nc == '!') && nn == '=') { int e = Operand(s, n + 2); Enqueue(f, new[] { n + 2, e }, role); return null; }
            if (p > 0 && s[p] == '=' && (s[p - 1] == '=' || s[p - 1] == '!'))
            {
                int q = Prev(s, p - 2);
                if (q >= 0 && s[q] == '"') { var st = f.strs.FirstOrDefault(x => x.close == q); if (st != null) Enqueue(f, new[] { st.start, st.close + 1 }, role); }
                return null;
            }
            while (nc == '.' || (nc == '?' && nn == '.'))
            {
                int w = Next(s, nc == '.' ? n + 1 : n + 2); string op = WordAt(s, w);
                if (op == "Length") return null;
                var a = Args(s, w, out _);
                if (TextTests.Contains(op) && a != null) { if (a.Count > 0) Enqueue(f, a[0], role); return null; }
                if (!TextOps.Contains(op) || a == null) return "." + op;
                end = Match(s, s.IndexOf('(', w)) + 1; n = Next(s, end); nc = n < s.Length ? s[n] : ' '; nn = n + 1 < s.Length ? s[n + 1] : ' ';
            }
            return Context(f, start, name, role, member, depth);
        }

        static int Operand(string s, int i) { i = Next(s, i); for (; i < s.Length; i++) { char c = s[i]; if (c == '"') { i = EndOfString(s, i, Interp(s, i)); continue; } if (!Id(c) && c != '.' && !char.IsWhiteSpace(c) && c != '$' && c != '@') return i; } return i; }

        /// What surrounds the expression that starts at pos.
        string Context(Src f, int pos, string name, ObfNameRole role, bool member, int depth)
        {
            string s = f.code;
            var inside = f.strs.Where(x => x.interp && x.open < pos && pos < x.close).OrderBy(x => x.open).FirstOrDefault();
            if (inside != null) return Context(f, inside.start, name, role, member, depth + 1);
            if (_sinkArgs.Contains(f.path + "|" + pos)) return null;
            int commas = 0;
            for (int i = pos - 1; i >= 0; i--)
            {
                char c = s[i];
                if (c == '"') { var st = f.strs.FirstOrDefault(x => x.close == i); i = st != null ? st.start : s.LastIndexOf('"', i - 1); if (i < 0) return "unreadable context"; continue; }
                if (c == ')' || c == ']' || c == '}')
                {
                    int d = 0;
                    for (; i >= 0; i--) { if (s[i] == '"') { var st = f.strs.FirstOrDefault(x => x.close == i); if (st != null) { i = st.start; continue; } } if (s[i] == ')' || s[i] == ']' || s[i] == '}') d++; else if (s[i] == '(' || s[i] == '[' || s[i] == '{') if (--d == 0) break; }
                    continue;
                }
                if (c == ',') { commas++; continue; }
                if (c == ';') return null;
                if (c == '{') return null;                                                          // { "key", value } / statement block
                if (c == '[')
                {
                    int r = Prev(s, i - 1); string dict = r >= 0 && Id(s[r]) ? WordBefore(s, r) : "";
                    return _bags.Contains(f.path + "|" + dict) || dict.Length == 0 ? null : dict + "[…]";
                }
                if (c == '=' && i > 0 && s[i - 1] != '=' && s[i - 1] != '!' && s[i - 1] != '<' && s[i - 1] != '>' && (i + 1 >= s.Length || s[i + 1] != '='))
                {
                    if (i + 1 < s.Length && s[i + 1] == '>') { var om = MethodAt(f, pos); return member || (om != null && !om.block) ? (member ? null : "returned from " + om.name) : "returned from a lambda"; }
                    int r = Prev(s, i - 1); if (r < 0 || !Id(s[r])) return "assignment";
                    if (member) return null;
                    string target = WordBefore(s, r);
                    // copied into a field / local: fine as long as that one only feeds analytics too
                    if (!_occ.TryGetValue(target, out var occ) || target == name && s[Prev(s, r - target.Length)] != '.') return null;
                    foreach (var o in occ) if ((o.src != f || o.pos != r - target.Length + 1) && (o.src == f || !_framework.Contains(target)))
                        { string why = ForeignUse(o.src, o.pos, target, role, true, depth + 2); if (why != null) return "stored in " + target + ", then " + why; }
                    return null;
                }
                if (Id(c)) { string w = WordBefore(s, i); i -= w.Length - 1; if (w == "return") return member ? null : "returned"; continue; }
                if (c != '(') continue;

                // ---- argument number commas of a call ----
                int cp = Prev(s, i - 1);
                if (cp >= 0 && s[cp] == '>') { int d = 0; for (; cp >= 0; cp--) { if (s[cp] == '>') d++; else if (s[cp] == '<' && --d == 0) break; } cp = Prev(s, cp - 1); }
                if (cp < 0 || !Id(s[cp])) return Context(f, i, name, role, member, depth + 1);        // grouping / tuple
                string callee = WordBefore(s, cp); int cpos = cp - callee.Length + 1; string rc = Receiver(s, cpos);
                var siblings = Args(s, cpos, out _);
                if (siblings != null && commas < siblings.Count && _sinkArgs.Contains(f.path + "|" + Next(s, siblings[commas][0]))) return null;
                switch (callee)
                {
                    case "if": case "while": case "nameof": case "IsNullOrEmpty": case "IsNullOrWhiteSpace": case "lock": case "for": return null;
                    case "return": return member ? null : "returned";
                    case "Enqueue": case "Push": return null;
                    case "Add": case "Contains": if (commas == 0 && Args(s, cpos, out _)?.Count == 1) return null; if (_bags.Contains(f.path + "|" + rc)) return null; break;
                    case "switch":
                    {
                        int close = Match(s, i), b = close < 0 ? -1 : Next(s, close + 1), be = b >= 0 && b < s.Length && s[b] == '{' ? Match(s, b) : -1;
                        if (be < 0) return null;
                        foreach (Match m in Regex.Matches(s.Substring(b, be - b), @"\bcase\b")) { int at = b + m.Index + 4, ce = s.IndexOf(':', at); if (ce > 0) Enqueue(f, new[] { at, ce }, role); }
                        return null;
                    }
                }
                if (rc == "Debug" || rc.EndsWith(".Debug")) return null;
                if (rc == "string" || rc == "String") return Context(f, cpos - rc.Length - 1 < 0 ? cpos : s.LastIndexOf(rc, cpos, StringComparison.Ordinal), name, role, member, depth + 1);
                if (callee == "Parameter" && IsNew(s, cpos)) return null;
                bool own = _methods.TryGetValue(callee, out var ms); bool isNew = IsNew(s, cpos); bool matched = false;
                if (own)
                    foreach (var m in ms)
                    {
                        if (isNew ? !m.ctor : !Reaches(f, cpos, m)) continue;
                        if (commas >= m.ps.Count || m.from < 0) { if (m.from < 0) matched = true; continue; }
                        matched = true;
                        if (_roles.TryGetValue(Key(m, commas), out var rl) && rl != ObfNameRole.None) continue;
                        if (!_checking.Add(Key(m, commas))) continue;
                        try
                        {
                            foreach (Match u in Regex.Matches(m.src.code.Substring(m.from, m.to - m.from), @"(?<![\w.])" + m.ps[commas].name + @"\b"))
                            { string why = ForeignUse(m.src, m.from + u.Index, m.ps[commas].name, role, false, depth + 1); if (why != null) return callee + "() → " + why; }
                        }
                        finally { _checking.Remove(Key(m, commas)); }
                    }
                return matched ? null : (rc.Length > 0 && rc.Length < 40 ? rc + "." : "") + callee + "()";
            }
            return null;
        }
        readonly HashSet<string> _checking = new HashSet<string>(StringComparer.Ordinal);

        // ==========================================================================================
        //  names the SERVER knows: never renamed, listed so nobody has to wonder
        // ==========================================================================================
        void FindServerKeys()
        {
            foreach (var spec in new[] { "GetValue|RemoteConfig|Remote Config key", "Child|Database|Realtime Database path", "GetReference|Database|database / storage path", "Collection|Firestore|Firestore collection",
                                         "Document|Firestore|Firestore document", "GetHttpsCallable|Functions|Cloud Function name", "SubscribeAsync|Messaging|messaging topic", "CustomData|AnalyticsService|Unity Analytics event (defined in the dashboard)" })
            {
                var sp = spec.Split('|');
                if (!_occ.TryGetValue(sp[0], out var occ)) continue;
                foreach (var o in occ)
                {
                    if (o.src.code.IndexOf(sp[1], StringComparison.Ordinal) < 0) continue;
                    var args = Args(o.src.code, o.pos, out _); if (args == null || args.Count == 0) continue;
                    int st = Next(o.src.code, args[0][0]); if (st >= o.src.code.Length || o.src.code[st] != '"') continue;
                    int e = EndOfString(o.src.code, st, false);
                    Review(o.src.raw.Substring(st + 1, e - st - 1), o.src.path, sp[2] + " — must match the server, kept");
                }
            }
        }

        void CountNameof()
        {
            if (!_occ.TryGetValue("nameof", out var occ)) return;
            foreach (var o in occ)
            {
                if (_nameofSent.Contains(o.src.path + "|" + o.pos)) continue;
                var args = Args(o.src.code, o.pos, out _); if (args == null || args.Count != 1) continue;
                string id = Regex.Match(o.src.code.Substring(args[0][0], args[0][1] - args[0][0]), @"([A-Za-z_]\w*)\s*$").Groups[1].Value;
                _r.nameofElsewhere.TryGetValue(id, out int c); _r.nameofElsewhere[id] = c + 1;
            }
        }

        // ==========================================================================================
        /// Replaces the reviewed names by position. A file edited since the scan is left alone.
        public static string Apply(string raw, List<ObfSpan> spans, Func<ObfSpan, string> alias, List<string> warnings, string path)
        {
            if (spans == null || spans.Count == 0) return raw;
            foreach (var sp in spans)
                if (sp.offset + sp.text.Length > raw.Length || string.CompareOrdinal(raw, sp.offset, sp.text, 0, sp.text.Length) != 0)
                { warnings.Add("file changed since the scan — analytics names in it were NOT aliased, scan again: " + path); return raw; }
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                string a = alias(spans[i]);
                if (a != null && a != spans[i].text) raw = raw.Substring(0, spans[i].offset) + a + raw.Substring(spans[i].offset + spans[i].text.Length);
            }
            return raw;
        }
    }
}
