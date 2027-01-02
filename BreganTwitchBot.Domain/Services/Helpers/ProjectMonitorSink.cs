using BreganTwitchBot.Domain.Enums;
using BreganTwitchBot.Domain.Interfaces.Helpers;
using Serilog.Configuration;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using System.Net;
using System.Net.Http.Json;

namespace BreganTwitchBot.Domain.Services.Helpers
{
    /// <summary>
    /// Sends the logs to Project Monitor (POST /api/logs), which shows them in the project's Logs tab and passes warnings and errors on
    /// to Telegram. The same file is in every project that logs there.
    /// Logging starts before the settings are loaded, so batches fail (and Serilog keeps them to try again) until
    /// <see cref="Start"/> is called. Without a ProjectMonitorApiKey setting nothing is sent.
    /// </summary>
    public class ProjectMonitorSink(HttpMessageHandler handler) : IBatchedLogEventSink
    {
        // Reached over the internal Docker network, like the heartbeat
        private const string LogsUrl = "http://ProjectMonitor:8080/api/logs";

        // lj: strings without quotes, as the console shows them
        private static readonly MessageTemplateTextFormatter MessageFormatter = new("{Message:lj}");

        // Not from IHttpClientFactory, which would log every request made to send the logs
        private readonly HttpClient _httpClient = new(handler) { Timeout = TimeSpan.FromSeconds(10) };

        private volatile bool _started;
        private string? _apiKey;

        public ProjectMonitorSink() : this(new SocketsHttpHandler())
        {
        }

        /// <summary>Keeps trying for an hour, so nothing is lost while Project Monitor is updated.</summary>
        public static BatchingOptions Batching => new() { BatchSizeLimit = 500, QueueLimit = 20000, RetryTimeLimit = TimeSpan.FromHours(1) };

        public void Start(IEnvironmentalSettingHelper environmentalSettingHelper)
        {
            _apiKey = environmentalSettingHelper.TryGetEnviromentalSettingValue(EnvironmentalSettingEnum.ProjectMonitorApiKey);
            _started = true;
        }

        public async Task EmitBatchAsync(IReadOnlyCollection<LogEvent> batch)
        {
            if (!_started)
            {
                throw new InvalidOperationException("The settings aren't loaded yet.");
            }

            if (string.IsNullOrWhiteSpace(_apiKey))
            {
                return;
            }

            using HttpRequestMessage request = new(HttpMethod.Post, LogsUrl) { Content = JsonContent.Create(new { events = batch.Select(ToRequest).ToList() }) };
            request.Headers.Add("X-ProjectMonitor-ApiKey", _apiKey);

            using HttpResponseMessage response = await _httpClient.SendAsync(request);

            // It will never take this batch, so don't hold up the ones behind it
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
            {
                return;
            }

            response.EnsureSuccessStatusCode();
        }

        private static object ToRequest(LogEvent logEvent)
        {
            using StringWriter message = new();
            MessageFormatter.Format(logEvent, message);

            return new
            {
                timestamp = logEvent.Timestamp,
                level = logEvent.Level.ToString(),
                message = message.ToString(),
                exception = logEvent.Exception?.ToString(),
                properties = logEvent.Properties.ToDictionary(x => x.Key, x => x.Value is ScalarValue scalar ? scalar.Value?.ToString() : x.Value.ToString())
            };
        }
    }
}
