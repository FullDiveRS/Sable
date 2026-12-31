namespace Sablec;

// ---------------------------------------------------------------------------
// .sableproj — the Sable project file (a small, csproj-flavoured subset of XML).
//
//   <Project Sable="1.0">
//     <PropertyGroup>
//       <AssemblyName>myapp</AssemblyName>
//       <OutputType>Exe</OutputType>          <!-- Exe | Library -->
//       <TargetArch>x64</TargetArch>          <!-- x64 | arm64 -->
//       <TargetOs>linux</TargetOs>            <!-- linux | win (default: host) -->
//       <HeapMb>1024</HeapMb>
//       <MainClass></MainClass>
//     </PropertyGroup>
//     <ItemGroup>
//       <Compile Include="src/**/*.sable" />
//       <Compile Include="lib/util.sable" />
//     </ItemGroup>
//   </Project>
//
// The XML reader is a hand-rolled scanner (no System.Xml dependency — the
// compiler stays on the plain BCL). Glob patterns support `*` within a path
// segment and `**` across segments, resolved relative to the project file.
// ---------------------------------------------------------------------------

public sealed class SableProj
{
    public Dictionary<string, string> Props = new(StringComparer.OrdinalIgnoreCase);
    public List<string> CompileGlobs = new();
    public string ProjPath;
    public string ProjDir => Path.GetDirectoryName(Path.GetFullPath(ProjPath));

    public string Prop(string name, string def = null) =>
        Props.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : def;

    public static SableProj Load(string path, List<Diagnostic> diags)
    {
        var p = new SableProj { ProjPath = path };
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e)
        {
            diags.Add(new Diagnostic($"cannot read project file '{path}': {e.Message}", new Span(path, 1, 1)));
            return p;
        }
        var src = text.Replace("\r\n", "\n");

        int pos = 0;
        int SkipTo(int from, char c) { int i = src.IndexOf(c, from); return i < 0 ? src.Length : i; }

        void Error(string msg) => diags.Add(new Diagnostic($"{Path.GetFileName(path)}: {msg}", new Span(path, 1, 1)));

        while (pos < src.Length)
        {
            int lt = src.IndexOf('<', pos);
            if (lt < 0) break;
            // XML comment
            if (src.Length - lt >= 4 && src.Substring(lt, 4) == "<!--")
            { int ci = src.IndexOf("-->", lt + 4, StringComparison.Ordinal); pos = ci < 0 ? src.Length : ci + 3; continue; }
            int nameStart = lt + 1;
            if (nameStart >= src.Length || !char.IsLetter(src[nameStart])) { pos = lt + 1; continue; }
            int nameEnd = nameStart;
            while (nameEnd < src.Length && (char.IsLetterOrDigit(src[nameEnd]) || src[nameEnd] == '_')) nameEnd++;
            string tag = src.Substring(nameStart, nameEnd - nameStart);
            int tagEnd = SkipTo(nameEnd, '>');
            if (tagEnd >= src.Length) { Error($"unterminated <{tag}>"); break; }
            string inner = src.Substring(nameEnd, tagEnd - nameEnd);

            bool selfClosing = inner.EndsWith("/");
            if (selfClosing) inner = inner.TrimEnd().TrimEnd('/');

            if (tag == "Compile")
            {
                string inc = ExtractAttr(inner, "Include");
                if (inc == null) Error("<Compile> needs an Include attribute");
                else p.CompileGlobs.Add(inc);
            }
            else if (!selfClosing)
            {
                // <Tag>value</Tag> is a property element ONLY when nothing is
                // nested between the open and close tags; container elements
                // (Project / PropertyGroup / ItemGroup) just continue parsing.
                int close = src.IndexOf($"</{tag}>", tagEnd, StringComparison.Ordinal);
                int nested = src.IndexOf('<', tagEnd);
                if (close >= 0 && (nested < 0 || close < nested))
                {
                    p.Props[tag] = src.Substring(tagEnd + 1, close - tagEnd - 1).Trim();
                    pos = close + tag.Length + 3;
                    continue;
                }
            }
            pos = tagEnd + 1;
        }
        return p;
    }

    static string ExtractAttr(string s, string name)
    {
        int i = s.IndexOf(name + "=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        int q1 = s.IndexOf('"', i);
        if (q1 < 0) return null;
        int q2 = s.IndexOf('"', q1 + 1);
        if (q2 < 0) return null;
        return s.Substring(q1 + 1, q2 - q1 - 1);
    }

    // Expand every Include glob into concrete .sable paths (deduped, ordered).
    public List<string> ExpandFiles(List<Diagnostic> diags)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in CompileGlobs)
        {
            string pattern = g.Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathRooted(pattern)) pattern = Path.Combine(ProjDir, pattern);
            int matched = 0;
            foreach (var f in Glob(pattern))
                if (seen.Add(Path.GetFullPath(f))) { files.Add(f); matched++; }
            if (matched == 0)
                diags.Add(new Diagnostic(
                    $"project '{Path.GetFileName(ProjPath)}': Include pattern '{g}' matched no files",
                    new Span(ProjPath, 1, 1)));
        }
        return files;
    }

    // minimal glob: `**` crosses directory levels, `*` stays within one segment
    static IEnumerable<string> Glob(string pattern)
    {
        string full = Path.GetFullPath(pattern);
        string root = Path.GetPathRoot(full) ?? "/";
        string[] parts = full.Substring(root.Length)
                             .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var results = new List<string>();
        Walk(root, parts, 0, results);
        return results.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    static void Walk(string dir, string[] parts, int i, List<string> into)
    {
        if (i >= parts.Length) return;
        string seg = parts[i];
        bool last = i == parts.Length - 1;
        if (seg == "**")
        {
            if (last) { CollectAllFiles(dir, into); return; }   // `dir/**` = every file under dir
            Walk(dir, parts, i + 1, into);                      // match zero directories
            foreach (var sub in SafeDirs(dir)) Walk(sub, parts, i, into);   // match one or more
        }
        else if (last)
        {
            if (seg.Contains('*'))
            {
                foreach (var f in SafeFiles(dir))
                    if (SegMatch(seg, Path.GetFileName(f))) into.Add(f);
            }
            else
            {
                string c = Path.Combine(dir, seg);
                if (File.Exists(c)) into.Add(c);
            }
        }
        else
        {
            if (seg.Contains('*'))
            {
                foreach (var sub in SafeDirs(dir))
                    if (SegMatch(seg, Path.GetFileName(sub))) Walk(sub, parts, i + 1, into);
            }
            else
            {
                string c = Path.Combine(dir, seg);
                if (Directory.Exists(c)) Walk(c, parts, i + 1, into);
            }
        }
    }

    static void CollectAllFiles(string d, List<string> into)
    {
        foreach (var f in SafeFiles(d)) into.Add(f);
        foreach (var sub in SafeDirs(d)) CollectAllFiles(sub, into);
    }

    static List<string> SafeDirs(string d) { try { return Directory.GetDirectories(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(); } catch { return new(); } }
    static List<string> SafeFiles(string d) { try { return Directory.GetFiles(d).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(); } catch { return new(); } }

    // one path segment: '*' wildcard, no '/' matching
    static bool SegMatch(string pat, string s)
    {
        pat = pat.ToLowerInvariant(); s = s.ToLowerInvariant();
        int pi = 0, si = 0, starP = -1, starS = 0;
        while (si < s.Length)
        {
            if (pi < pat.Length && (pat[pi] == s[si] || pat[pi] == '?')) { pi++; si++; }
            else if (pi < pat.Length && pat[pi] == '*') { starP = pi++; starS = si; }
            else if (starP >= 0) { pi = starP + 1; si = ++starS; }
            else return false;
        }
        while (pi < pat.Length && pat[pi] == '*') pi++;
        return pi == pat.Length;
    }
}
