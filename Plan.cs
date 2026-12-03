using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using YamlDotNet.Serialization;

namespace Drtui;

internal sealed record PlanLayer(
    string Id,
    int Order,
    string Name,
    string Description,
    bool IsCutover,
    IReadOnlyList<JsonNode?> BackupSteps,
    IReadOnlyList<JsonNode?> RestoreSteps);

internal sealed record Plan(JsonObject Document)
{
    internal static readonly string[] CanonicalLayerOrder =
        ["trust", "compute", "platform", "data", "workloads", "edge"];

    public string ApiVersion => (string?)Document["apiVersion"] ?? "drtui.io/v1alpha1";
    public bool IsLayered => Document["layers"] is JsonArray;
    public JsonObject Metadata => Document["metadata"]!.AsObject();
    public JsonObject Inputs => Document["inputs"] as JsonObject ?? new JsonObject();
    public JsonObject Providers => Document["providers"]!.AsObject();

    public IReadOnlyList<PlanLayer> Layers
    {
        get
        {
            if (Document["layers"] is not JsonArray rawLayers) return [];
            var result = new List<PlanLayer>(rawLayers.Count);
            foreach (var node in rawLayers)
            {
                if (node is not JsonObject obj) continue;
                var id = (string?)obj["id"] ?? "";
                var order = Array.IndexOf(CanonicalLayerOrder, id);
                var name = (string?)obj["name"] ?? id;
                var description = (string?)obj["description"] ?? "";
                var isCutover = (bool?)obj["cutover"] ?? string.Equals(id, "edge", StringComparison.Ordinal);
                var backup = obj["backup"]?["steps"] is JsonArray bArr ? bArr.ToArray() : [];
                var restore = obj["restore"]?["steps"] is JsonArray rArr ? rArr.ToArray() : [];
                result.Add(new PlanLayer(id, order, name, description, isCutover, backup, restore));
            }
            return result;
        }
    }

    public IReadOnlyList<JsonNode?> Steps =>
        Document["steps"] is JsonArray flat
            ? flat.ToArray()
            : Layers.SelectMany(layer => layer.RestoreSteps).ToArray();

    public IReadOnlyList<JsonNode?> BackupSteps =>
        Layers.SelectMany(layer => layer.BackupSteps).ToArray();

    public PlanLayer? LayerOfStep(string stepId, bool backup = false)
    {
        foreach (var layer in Layers)
        {
            var steps = backup ? layer.BackupSteps : layer.RestoreSteps;
            if (steps.Any(step => string.Equals((string?)step?["id"], stepId, StringComparison.Ordinal)))
                return layer;
        }
        return null;
    }
}

internal static class PlanLoader
{
    private static readonly JsonSchema SchemaV1Alpha1 = JsonSchema.FromText(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "drp.schema.json")));

    private static readonly JsonSchema SchemaV1Alpha2 = JsonSchema.FromText(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "drp.v1alpha2.schema.json")));

    public static string[] Discover(string root)
    {
        var resolved = ResolvePath(root);
        if (File.Exists(resolved)) return [resolved];
        if (!Directory.Exists(resolved)) throw new FileNotFoundException($"Plan path not found: {root}");
        return Directory.GetDirectories(resolved)
            .Select(folder => Path.Combine(folder, "plan.drp.yaml"))
            .Where(File.Exists)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public static Plan Load(string path)
    {
        var resolved = ResolvePath(path);
        if (new FileInfo(resolved).Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Plan exceeds 4 MiB limit");

        var yaml = new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build();
        var value = yaml.Deserialize<object>(File.ReadAllText(resolved));
        var document = JsonSerializer.SerializeToNode(value) as JsonObject
            ?? throw new InvalidDataException("Plan must be a YAML object");

        var apiVersion = (string?)document["apiVersion"];
        var schema = apiVersion == "drtui.io/v1alpha2" ? SchemaV1Alpha2 : SchemaV1Alpha1;
        var result = schema.Evaluate(document, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (!result.IsValid)
            throw new InvalidDataException($"Invalid plan: {JsonSerializer.Serialize(result)}");

        var plan = new Plan(document);
        if (plan.IsLayered)
            ValidateLayers(plan);
        else
            ValidateDependencies(plan.Steps);

        return plan;
    }

    internal static void ValidateLayers(Plan plan)
    {
        var layers = plan.Layers;
        if (layers.Count == 0)
            throw new InvalidDataException("Layered plan must declare at least one layer.");

        var lastOrder = -1;
        var seenLayers = new HashSet<string>(StringComparer.Ordinal);
        var restoreStepLayer = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var layer in layers)
        {
            if (layer.Order < 0)
                throw new InvalidDataException($"Unknown layer '{layer.Id}'.");
            if (!seenLayers.Add(layer.Id))
                throw new InvalidDataException($"Duplicate layer '{layer.Id}'.");
            if (layer.Order < lastOrder)
                throw new InvalidDataException(
                    $"Layer '{layer.Id}' is out of canonical order ({string.Join(" -> ", Plan.CanonicalLayerOrder)}).");
            lastOrder = layer.Order;

            foreach (var step in layer.RestoreSteps)
            {
                var id = (string?)step?["id"];
                if (id is not null && !restoreStepLayer.TryAdd(id, layer.Order))
                    throw new InvalidDataException($"Duplicate step id {id}");
            }
        }

        var restoreSteps = plan.Steps;
        if (restoreSteps.Count == 0)
            throw new InvalidDataException("Layered plan must contain at least one restore step.");

        foreach (var step in restoreSteps)
        {
            var id = (string)step!["id"]!;
            var stepOrder = restoreStepLayer[id];
            foreach (var dep in step["needs"]?.AsArray() ?? new JsonArray())
            {
                var needed = (string)dep!;
                if (restoreStepLayer.TryGetValue(needed, out var depOrder) && depOrder > stepOrder)
                    throw new InvalidDataException(
                        $"Restore step '{id}' cannot depend on '{needed}' from a later layer.");
            }
        }

        ValidateDependencies(restoreSteps);

        var backupSteps = plan.BackupSteps;
        if (backupSteps.Count > 0)
            ValidateDependencies(backupSteps);
    }

    internal static string ResolvePath(string path)
    {
        if (File.Exists(path) || Directory.Exists(path) || Path.IsPathRooted(path))
            return path;

        var bundled = Path.Combine(AppContext.BaseDirectory, path);
        return File.Exists(bundled) || Directory.Exists(bundled) ? bundled : path;
    }

    internal static string[] ValidateDependencies(JsonArray steps) =>
        ValidateDependencies((IReadOnlyList<JsonNode?>)steps.ToArray());

    internal static string[] ValidateDependencies(IReadOnlyList<JsonNode?> steps)
    {
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < steps.Count; index++)
        {
            var id = (string?)steps[index]?["id"] ?? throw new InvalidDataException($"Step at position {index} has no id");
            if (!indices.TryAdd(id, index)) throw new InvalidDataException($"Duplicate step id {id}");
        }

        var indegree = indices.Keys.ToDictionary(id => id, _ => 0, StringComparer.Ordinal);
        var dependents = indices.Keys.ToDictionary(id => id, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var step in steps)
        {
            var id = (string)step!["id"]!;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dependency in step["needs"]?.AsArray() ?? new JsonArray())
            {
                var needed = (string)dependency!;
                if (!indices.ContainsKey(needed)) throw new InvalidDataException($"Step {id} needs unknown step {needed}");
                if (!seen.Add(needed)) throw new InvalidDataException($"Step {id} repeats dependency {needed}");
                indegree[id]++;
                dependents[needed].Add(id);
            }
        }

        var order = new List<string>();
        var ready = new SortedSet<int>(indices.Where(item => indegree[item.Key] == 0).Select(item => item.Value));
        while (ready.Count > 0)
        {
            var index = ready.Min;
            ready.Remove(index);
            var id = (string)steps[index]!["id"]!;
            order.Add(id);
            foreach (var dependent in dependents[id])
                if (--indegree[dependent] == 0) ready.Add(indices[dependent]);
        }
        if (order.Count != steps.Count) throw new InvalidDataException("Plan contains a cyclic dependency");
        return order.ToArray();
    }
}