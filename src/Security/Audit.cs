using System.Text.Json;

namespace OperationsLab.Security;

public sealed class Audit(string directory)
{
    private readonly object gate = new();
    private readonly string file = Path.Combine(directory, "security.jsonl");
    public record Entry(DateTimeOffset Time, Guid? Actor, string Event, bool Success, Guid? Target);

    public void Write(Guid? actor, string action, bool success, Guid? target = null)
    {
        lock (gate)
        {
            var line = JsonSerializer.Serialize(new Entry(DateTimeOffset.UtcNow, actor, action, success, target)) + "\n";
            if (File.Exists(file) && new FileInfo(file).Length + line.Length > 1024 * 1024)
                File.Move(file, file + ".1", true);
            File.AppendAllText(file, line);
        }
    }

    public Entry?[] Recent()
    {
        lock (gate)
            return new[] { file + ".1", file }.Where(File.Exists)
                .SelectMany(path => File.ReadLines(path)).TakeLast(100).Reverse()
                .Select(line => JsonSerializer.Deserialize<Entry>(line)).ToArray();
    }
}
