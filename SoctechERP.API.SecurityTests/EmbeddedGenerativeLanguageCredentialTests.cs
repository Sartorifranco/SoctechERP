using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SoctechERP.API.SecurityTests;

public class EmbeddedGenerativeLanguageCredentialTests
{
    // Shape of a Google API key literal. The test never contains a real key.
    private static readonly Regex KeyShape = new(@"AIza[0-9A-Za-z_\-]{20,}", RegexOptions.Compiled);

    [Fact]
    public void AssemblyAndShippedConfig_DoNotEmbedGenerativeLanguageKey()
    {
        var assemblyPath = typeof(SoctechERP.API.Services.AiAssistant).Assembly.Location;
        var hits = new List<string>();

        using (var module = ModuleDefinition.ReadModule(assemblyPath))
        {
            foreach (var type in module.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                    {
                        continue;
                    }

                    foreach (var instruction in method.Body.Instructions)
                    {
                        if (instruction.OpCode != OpCodes.Ldstr || instruction.Operand is not string literal)
                        {
                            continue;
                        }

                        if (KeyShape.IsMatch(literal))
                        {
                            hits.Add($"{type.FullName}::{method.Name}");
                        }
                    }
                }
            }
        }

        var projectDir = FindApiProjectDirectory();
        foreach (var file in Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            var extension = Path.GetExtension(file);
            if (extension is not (".cs" or ".json" or ".config" or ".xml" or ".env" or ".txt" or ".yml" or ".yaml"))
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (KeyShape.IsMatch(lines[i]))
                {
                    var relative = Path.GetRelativePath(projectDir, file).Replace('\\', '/');
                    hits.Add($"{relative}:{i + 1}");
                }
            }
        }

        Assert.True(hits.Count == 0,
            "A Generative Language API key is compiled or shipped in source. Load it from a secret store instead. Locations: "
            + string.Join(", ", hits.Distinct()));
    }

    private static string FindApiProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "SoctechERP.API");
            if (File.Exists(Path.Combine(candidate, "SoctechERP.API.csproj")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate SoctechERP.API from the test output directory.");
    }
}
