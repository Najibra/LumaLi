using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LcdStudio.Core;

public static class ExternalSensorPipe
{
    public static async Task RunAsync(
        Action<string, float> updateSensor,
        Action<string, string, string, float, float, float> registerSensor,
        Action<string, string, string> registerTextSensor,
        CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(
                    "LumaLi.Sensors",
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await pipe.WaitForConnectionAsync(token);

                using var reader = new StreamReader(pipe);

                while (!token.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(token);

                    if (line == null)
                        break;

                    if (line.Length > 16384)
                        break;

                    try
                    {
                        using var json = JsonDocument.Parse(line);

                        if (!json.RootElement.TryGetProperty(
                            "sensors", out JsonElement sensors) ||
                            sensors.ValueKind != JsonValueKind.Array)
                            continue;


                        foreach (JsonElement sensor in sensors.EnumerateArray())
                        {
                            if (sensor.ValueKind != JsonValueKind.Object)
                                continue;

                            // Read and validate the sensor ID
                            if (!sensor.TryGetProperty("id", out JsonElement idElement) ||
                                idElement.ValueKind != JsonValueKind.String ||
                                !sensor.TryGetProperty("value", out JsonElement valueElement))
                                continue;

                            string? id = idElement.GetString();

                            if (string.IsNullOrWhiteSpace(id) ||
                                !id.StartsWith("external.", StringComparison.Ordinal) ||
                                id.Length > 128)
                                continue;

                            // Handle numeric sensor values
                            if (valueElement.ValueKind == JsonValueKind.Number &&
                                valueElement.TryGetSingle(out float value) &&
                                float.IsFinite(value))
                            {
                                if (sensor.TryGetProperty("name", out JsonElement nameElement) &&
                                    nameElement.ValueKind == JsonValueKind.String &&
                                    sensor.TryGetProperty("unit", out JsonElement unitElement) &&
                                    unitElement.ValueKind == JsonValueKind.String &&
                                    sensor.TryGetProperty("min", out JsonElement minElement) &&
                                    minElement.ValueKind == JsonValueKind.Number &&
                                    sensor.TryGetProperty("max", out JsonElement maxElement) &&
                                    maxElement.ValueKind == JsonValueKind.Number &&
                                    minElement.TryGetSingle(out float min) &&
                                    maxElement.TryGetSingle(out float max))
                                {
                                    string? name = nameElement.GetString();
                                    string? unit = unitElement.GetString();

                                    if (!string.IsNullOrWhiteSpace(name) &&
                                        unit != null &&
                                        name.Length <= 128 &&
                                        unit.Length <= 32 &&
                                        float.IsFinite(min) &&
                                        float.IsFinite(max) &&
                                        min < max)
                                    {
                                        registerSensor(id, name, unit, min, max, value);
                                        continue;
                                    }
                                }

                                // Existing numeric sensor without metadata
                                updateSensor(id, value);
                            }

                            // Handle string sensor values
                            else if (valueElement.ValueKind == JsonValueKind.String)
                            {
                                string? textValue = valueElement.GetString();

                                if (textValue == null || textValue.Length > 1024)
                                    continue;

                                // Require a name for initial text registration
                                if (sensor.TryGetProperty("name", out JsonElement nameElement) &&
                                    nameElement.ValueKind == JsonValueKind.String)
                                {
                                    string? name = nameElement.GetString();

                                    if (!string.IsNullOrWhiteSpace(name) &&
                                        name.Length <= 128)
                                    {
                                        registerTextSensor(id, name, textValue);
                                    }
                                }
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore invalid JSON messages.
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"External sensor message error: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
                when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"External sensor pipe error: {ex.Message}");

                try
                {
                    await Task.Delay(1000, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}