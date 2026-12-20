using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aura.Presence.Sdk;

namespace Aura.Presence.App;

public sealed class JsonFiles(AppLog log)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HashSet<string> _unreadable = [];

    public void Write<T>(string file, T value)
    {
        if (_unreadable.Contains(file))
            return;

        try
        {
            var fresh = file + ".new";

            using (var stream = File.Create(fresh))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }

            File.Move(fresh, file, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Error($"Couldn't save {Path.GetFileName(file)}.", exception);
        }
    }

    public T? Load<T>(string file) where T : class
    {
        if (!File.Exists(file))
            return null;

        try
        {
            try
            {
                return JsonSerializer.Deserialize<T>(ReadPatiently(file), Json);
            }
            catch (JsonException exception)
            {
                File.Move(file, file + ".broken", overwrite: true);
                log.Error($"{Path.GetFileName(file)} is damaged; Aura keeps it as {Path.GetFileName(file)}.broken and starts a new one.", exception);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _unreadable.Add(file);
            log.Error($"Couldn't read {Path.GetFileName(file)}; Aura doesn't save to it until the next start.", exception);
        }

        return null;
    }

    private static string ReadPatiently(string file)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                return File.ReadAllText(file);
            }
            catch (IOException) when (tries < 4)
            {
                Thread.Sleep(50);
            }
        }
    }
}
