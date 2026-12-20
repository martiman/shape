using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Shape.Tests;

/// <summary>Module layer (docs/shape/MODULES.md) — mirror of php/tests/Modules.phpt, reading the shared modules.json.</summary>
public sealed class ModulesTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "modules.json"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("modules.json not found");
    }

    private static List<string> Check(string root, string srcRoot)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "modules.json")));
        var core = doc.RootElement.GetProperty("coreApi").GetProperty("dotnet").EnumerateArray().Select(e => e.GetString()!).ToList();
        var modules = doc.RootElement.GetProperty("modules").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        var violations = new List<string>();
        var use = new Regex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(Shape(?:\.[A-Za-z0-9_]+)*)\s*;", RegexOptions.Multiline);
        foreach (var (name, m) in modules)
        {
            var ns = m.GetProperty("dotnet").GetString()!;
            var allowed = new List<string> { ns };
            foreach (var req in m.GetProperty("requires").EnumerateArray())
            {
                if (!modules.TryGetValue(req.GetString()!, out var r)) { violations.Add($"{name}: requires unknown module '{req}'"); continue; }
                allowed.Add(r.GetProperty("dotnet").GetString()!);
            }
            var dir = Path.Combine(srcRoot, ns["Shape.".Length..].Replace('.', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) { violations.Add($"{name}: directory {dir} does not exist"); continue; }
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                foreach (Match u in use.Matches(File.ReadAllText(file)))
                {
                    var n = u.Groups[1].Value;
                    if (!allowed.Concat(core).Any(a => n == a || n.StartsWith(a + ".", StringComparison.Ordinal)))
                        violations.Add($"{name}: {Path.GetRelativePath(srcRoot, file)} uses {n}");
                }
        }
        return violations;
    }

    [Fact]
    public void Modules_use_only_their_own_namespace_required_modules_and_the_core_api()
    {
        var root = Root();
        Assert.Empty(Check(root, Path.Combine(root, "dotnet", "src", "Shape")));
    }

    [Fact]
    public void Manifest_is_consistent_and_a_violation_is_found()
    {
        var root = Root();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "modules.json")));
        var modules = doc.RootElement.GetProperty("modules").EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        foreach (var (name, m) in modules)
        {
            Assert.True(Directory.Exists(Path.Combine(root, "php", "packages", "shape", "src", "Shape", m.GetProperty("php").GetString()!["Shape\\".Length..])), name);
            Assert.True(Directory.Exists(Path.Combine(root, "dotnet", "src", m.GetProperty("dotnet").GetString()!.Replace('.', Path.DirectorySeparatorChar))), name);
            foreach (var r in m.GetProperty("requires").EnumerateArray())
            {
                Assert.True(modules.ContainsKey(r.GetString()!), $"{name} requires {r}");
                Assert.DoesNotContain(name, modules[r.GetString()!].GetProperty("requires").EnumerateArray().Select(x => x.GetString()));
            }
        }

        var tmp = Path.Combine(Path.GetTempPath(), "shape-modcheck-" + Guid.NewGuid().ToString("N")[..6]);
        foreach (var d in new[] { "Audit", "Notify", "Upload", "Pdf" }) Directory.CreateDirectory(Path.Combine(tmp, d));
        File.Copy(Path.Combine(root, "modules.json"), Path.Combine(tmp, "modules.json"));
        File.WriteAllText(Path.Combine(tmp, "Audit", "Bad.cs"), "using Shape.Core;\nusing Shape.Pdf;\nusing Shape.Http;\nnamespace Shape.Audit { class Bad {} }\n");
        var v = Check(tmp, tmp);
        Directory.Delete(tmp, true);
        Assert.Equal(2, v.Count);
        Assert.Contains(v, x => x.Contains("Shape.Pdf"));
        Assert.Contains(v, x => x.Contains("Shape.Http"));
    }
}
