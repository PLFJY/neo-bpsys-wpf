using System.Text.Json.Nodes;
using System.Threading.Channels;

internal sealed partial class SceneState
{
    private readonly string _modelStatusSession = Guid.NewGuid().ToString("N");
    private long _modelStatusSequence;
    private sealed record ModelStatus(long Generation, bool Successful);
    private readonly Dictionary<Channel<string>, Dictionary<int, ModelStatus>> _modelStatuses = [];
    private readonly Dictionary<int, (long Generation, int Ready, int Failed)> _publishedModelStatuses = [];
    private void ReportModelStatus(Channel<string> client, JsonObject command)
    {
        var slot = command["slot"]?.GetValue<int>();
        var generation = command["generation"]?.GetValue<long>();
        var successful = command["successful"]?.GetValue<bool>();
        if (slot is not (>= 0 and <= 4) || generation == null || successful == null ||
            _snapshot?["characters"] is not JsonArray characters || !characters.OfType<JsonObject>().Any(character =>
                character["slot"]?.GetValue<int>() == slot && character["generation"]?.GetValue<long>() == generation && character["model"] != null)) return;
        if (!_modelStatuses.TryGetValue(client, out var statuses)) _modelStatuses[client] = statuses = [];
        statuses[slot.Value] = new(generation.Value, successful.Value);
    }
    private List<string> CollectModelStatuses()
    {
        var result = new List<string>();
        if (_snapshot?["characters"] is not JsonArray characters) return result;
        foreach (var character in characters.OfType<JsonObject>())
        {
            var slot = character["slot"]!.GetValue<int>(); var generation = character["generation"]!.GetValue<long>();
            var statuses = _modelStatuses.Values.Select(values => values.GetValueOrDefault(slot)).Where(status => status?.Generation == generation).ToArray();
            var ready = statuses.Count(status => status!.Successful); var failed = statuses.Length - ready;
            var next = (generation, ready, failed);
            if (_publishedModelStatuses.TryGetValue(slot, out var previous) && previous == next) continue;
            _publishedModelStatuses[slot] = next;
            result.Add(new JsonObject { ["type"] = "modelRenderStatus", ["statusSession"] = _modelStatusSession, ["statusSequence"] = ++_modelStatusSequence, ["slot"] = slot, ["generation"] = generation, ["ready"] = ready, ["failed"] = failed }.ToJsonString());
        }
        return result;
    }
    private async Task QueueModelStatusesAsync(long generation, IEnumerable<string> statuses, CancellationToken token)
    {
        foreach (var status in statuses)
            if (IsCurrentSession(generation)) await Commands.Writer.WriteAsync((generation, status), token);
    }
}
