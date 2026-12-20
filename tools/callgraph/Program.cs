using System.Text.RegularExpressions;

namespace CallGraph;

/// <summary>
/// 重编译代码的静态调用图工具。
/// <para>
/// 解析 <c>build/recompiled/ARM9/funcs_*.cs</c>，按"函数定义 → 内部出现的 FUN_xxx(ctx) 调用"建边，
/// 然后可以：
///   callgraph up   &lt;addr&gt; [depth]   谁调用了它（向上追溯到入口）
///   callgraph down &lt;addr&gt; [depth]   它调用了谁
///   callgraph roots [depth]          只被极少函数调用的"顶层"函数（可能的菜单/状态机入口）
/// </para>
/// 用途：从已知的无线/IPC 函数往上追，找出"玩家触发联机"的路径。
/// </summary>
internal static partial class Program
{
    private sealed record Edge(string Caller, string Callee, string File, int Line);

    [GeneratedRegex(@"public static void (FUN_[0-9A-F]{8})\(RecompContext")]
    private static partial Regex OwnerPattern();

    [GeneratedRegex(@"\b(?:Patches\.)?(FUN_[0-9A-F]{8})\(ctx\)")]
    private static partial Regex CallPattern();

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: callgraph up|down <addr|FUN_xxx> [depth]");
            Console.WriteLine("       callgraph roots [minCallers]");
            return 1;
        }

        string root = FindRepoRoot();
        string dir = Path.Combine(root, "build", "recompiled", "ARM9");
        if (!Directory.Exists(dir))
        {
            Console.WriteLine($"not found: {dir}");
            return 2;
        }

        var edges = BuildEdges(dir, out int files, out int functions);
        Console.WriteLine($"# parsed {files} files, {functions} functions, {edges.Count} call edges");

        var byCallee = edges.GroupBy(e => e.Callee).ToDictionary(g => g.Key, g => g.ToList());
        var byCaller = edges.GroupBy(e => e.Caller).ToDictionary(g => g.Key, g => g.ToList());

        string mode = args[0].ToLowerInvariant();
        if (mode == "roots")
        {
            int minCallers = args.Length > 1 && int.TryParse(args[1], out int m) ? m : 0;
            var allFunctions = edges.Select(e => e.Caller).Concat(edges.Select(e => e.Callee)).Distinct().ToList();
            var roots = allFunctions
                .Select(f => (Function: f, Callers: byCallee.TryGetValue(f, out var c) ? c.Count : 0))
                .Where(x => x.Callers <= minCallers)
                .OrderBy(x => x.Function)
                .ToList();
            foreach (var (function, callers) in roots)
            {
                Console.WriteLine($"{function}  callers={callers}");
            }

            return 0;
        }

        if (args.Length < 2)
        {
            Console.WriteLine("missing target");
            return 1;
        }

        string target = Normalize(args[1]);
        int depth = args.Length > 2 && int.TryParse(args[2], out int d) ? d : 6;

        if (mode == "up")
        {
            Walk(target, depth, byCallee, up: true, []);
        }
        else
        {
            Walk(target, depth, byCaller, up: false, []);
        }

        return 0;
    }

    private static void Walk(string node, int depth, Dictionary<string, List<Edge>> map, bool up, HashSet<string> path)
    {
        Console.WriteLine($"{new string(' ', (6 - depth) * 2)}{node}");
        if (depth == 0 || !path.Add(node))
        {
            return;
        }

        if (!map.TryGetValue(node, out var edges))
        {
            path.Remove(node);
            return;
        }

        var next = up ? edges.Select(e => e.Caller).Distinct() : edges.Select(e => e.Callee).Distinct();
        foreach (string child in next.Take(24))
        {
            Walk(child, depth - 1, map, up, path);
        }

        path.Remove(node);
    }

    private static string Normalize(string value)
    {
        if (value.StartsWith("FUN_", StringComparison.OrdinalIgnoreCase))
        {
            return value.ToUpperInvariant().Replace("0X", "0x");
        }

        string hex = value.Replace("0x", "", StringComparison.OrdinalIgnoreCase).Trim();
        return $"FUN_{hex.ToUpperInvariant()}";
    }

    private static List<Edge> BuildEdges(string dir, out int files, out int functions)
    {
        var edges = new List<Edge>();
        files = 0;
        functions = 0;

        foreach (string file in Directory.EnumerateFiles(dir, "funcs_*.cs").OrderBy(f => f))
        {
            files++;
            string owner = "";
            int lineNumber = 0;
            foreach (string line in File.ReadLines(file))
            {
                lineNumber++;
                Match ownerMatch = OwnerPattern().Match(line);
                if (ownerMatch.Success)
                {
                    owner = ownerMatch.Groups[1].Value;
                    functions++;
                    continue;
                }

                if (owner.Length == 0 || !line.Contains("(ctx)", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match call in CallPattern().Matches(line))
                {
                    string callee = call.Groups[1].Value;
                    if (callee != owner)
                    {
                        edges.Add(new Edge(owner, callee, Path.GetFileName(file), lineNumber));
                    }
                }
            }
        }

        return edges;
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "build", "recompiled")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? Directory.GetCurrentDirectory();
    }
}
