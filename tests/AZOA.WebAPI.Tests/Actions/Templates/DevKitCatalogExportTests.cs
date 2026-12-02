using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Services.Actions.Templates;
using Xunit;

namespace AZOA.WebAPI.Tests.Actions.Templates;

/// <summary>
/// Exports the template catalogue to devkit/generated/templates.json (the DevKit generator's offline input)
/// and fails when the committed file is stale. Regenerate with AZOA_DEVKIT_EXPORT=1; see devkit/AGENTS.md.
/// </summary>
public class DevKitCatalogExportTests
{
    private const string ExportSwitch = "AZOA_DEVKIT_EXPORT";

    [Fact]
    public void CommittedTemplatesJson_MatchesTheCatalogue()
    {
        var path = Path.Combine(FindRepoRoot(), "devkit", "generated", "templates.json");
        var exported = Export();

        if (Environment.GetEnvironmentVariable(ExportSwitch) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, exported, new UTF8Encoding(false));
        }

        Assert.True(File.Exists(path), $"devkit/generated/templates.json is missing; run once with {ExportSwitch}=1.");
        Assert.Equal(exported, File.ReadAllText(path).Replace("\r\n", "\n"));
    }

    /// <summary>Deterministic, LF-only JSON: catalogue order, camelCase, the create-action payload per template.</summary>
    private static string Export()
    {
        var templates = new JsonArray();
        foreach (var template in WorkflowTemplateCatalog.All)
        {
            var built = WorkflowTemplateBuilder.Build(template);
            var steps = new JsonArray();
            for (var index = 0; index < template.Steps.Count; index++)
            {
                var step = template.Steps[index];
                steps.Add(new JsonObject
                {
                    ["name"] = step.Key,
                    ["label"] = step.Label,
                    ["nodeType"] = step.NodeType.ToString(),
                    ["does"] = step.Does,
                    ["reads"] = step.Reads,
                    ["makes"] = step.Makes,
                    ["waitsFor"] = step.WaitsFor,
                    ["isEntry"] = step.IsEntry,
                    ["isTerminal"] = step.IsTerminal,
                });
            }

            // The body POST /api/Action accepts: edges address nodes by index in this array.
            var keys = template.Steps.Select(step => step.Key).ToList();
            var payloadNodes = new JsonArray();
            for (var index = 0; index < template.Steps.Count; index++)
            {
                var step = template.Steps[index];
                payloadNodes.Add(new JsonObject
                {
                    ["name"] = step.Key,
                    ["nodeType"] = step.NodeType.ToString(),
                    ["config"] = built.Nodes[index].Config,
                    ["isEntry"] = step.IsEntry,
                    ["isTerminal"] = step.IsTerminal,
                });
            }
            var payloadEdges = new JsonArray();
            var edges = new JsonArray();
            foreach (var edge in template.Edges)
            {
                payloadEdges.Add(new JsonObject
                {
                    ["sourceNodeId"] = keys.IndexOf(edge.From),
                    ["targetNodeId"] = keys.IndexOf(edge.To),
                    ["edgeType"] = edge.Type.ToString(),
                });
                edges.Add(new JsonObject { ["from"] = edge.From, ["to"] = edge.To, ["type"] = edge.Type.ToString() });
            }

            templates.Add(new JsonObject
            {
                ["id"] = template.Id,
                ["name"] = template.Name,
                ["outcome"] = template.Outcome,
                ["complexity"] = template.Complexity.ToString().ToLowerInvariant(),
                ["situation"] = template.Situation,
                ["financialEvents"] = ToArray(template.FinancialEvents),
                ["adapt"] = ToArray(template.Adapt),
                ["rules"] = ToArray(template.Rules),
                ["limits"] = template.Limits,
                ["steps"] = steps,
                ["edges"] = edges,
                ["createPayload"] = new JsonObject
                {
                    ["name"] = template.Name,
                    ["description"] = template.Outcome,
                    ["nodes"] = payloadNodes,
                    ["edges"] = payloadEdges,
                    ["isPublic"] = false,
                },
            });
        }

        var root = new JsonObject { ["templates"] = templates };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .Replace("\r\n", "\n") + "\n";
    }

    private static JsonArray ToArray(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }
}
