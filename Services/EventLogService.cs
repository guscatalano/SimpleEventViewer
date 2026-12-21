using System.Collections.Concurrent;
using System.IO;
using System.Xml;
using SimpleEventViewer.Models;
using System.Diagnostics.Eventing.Reader;

namespace SimpleEventViewer.Services;

public class EventLogService
{
    private static readonly Lazy<EventLogService> _instance = new(() => new EventLogService());
    public static EventLogService Instance => _instance.Value;

    private readonly ConcurrentBag<EventLogEntry> _events = new();
    private readonly ConcurrentDictionary<string, int> _sourceCounts = new();
    private readonly ConcurrentDictionary<string, int> _processCounts = new();
    private readonly ConcurrentDictionary<string, int> _userCounts = new();
    private readonly ConcurrentDictionary<string, int> _computerCounts = new();
    private readonly ConcurrentDictionary<string, int> _channelCounts = new();

    public IReadOnlyList<EventLogEntry> Events => _events.ToList().AsReadOnly();

    /// <summary>
    /// Human-readable label for whatever was last loaded (e.g. "Live system logs"
    /// or a filename). Mirrors what's shown in the UI status bar; exposed so the
    /// MCP server can report it. Defaults to "Live system logs" since that's
    /// what the app auto-loads on launch.
    /// </summary>
    public string CurrentSource { get; set; } = "Live system logs";
    public IReadOnlyDictionary<string, int> SourceCounts => _sourceCounts.ToDictionary(k => k.Key, v => v.Value);
    public IReadOnlyDictionary<string, int> ProcessCounts => _processCounts.ToDictionary(k => k.Key, v => v.Value);
    public IReadOnlyDictionary<string, int> UserCounts => _userCounts.ToDictionary(k => k.Key, v => v.Value);
    public IReadOnlyDictionary<string, int> ComputerCounts => _computerCounts.ToDictionary(k => k.Key, v => v.Value);
    public IReadOnlyDictionary<string, int> ChannelCounts => _channelCounts.ToDictionary(k => k.Key, v => v.Value);

    private EventLogService() { }

    private void TrackCounts(EventLogEntry entry)
    {
        _sourceCounts.AddOrUpdate(entry.ProviderName, 1, (k, c) => c + 1);
        if (entry.ProcessId > 0)
            _processCounts.AddOrUpdate(entry.ProcessId.ToString(), 1, (k, c) => c + 1);
        if (!string.IsNullOrEmpty(entry.Username))
            _userCounts.AddOrUpdate(entry.Username, 1, (k, c) => c + 1);
        if (!string.IsNullOrEmpty(entry.Computer))
            _computerCounts.AddOrUpdate(entry.Computer, 1, (k, c) => c + 1);
        if (!string.IsNullOrEmpty(entry.Channel))
            _channelCounts.AddOrUpdate(entry.Channel, 1, (k, c) => c + 1);
    }

    private static string BuildQuery(TimeSpan? lookback, DateTime? start = null, DateTime? end = null)
    {
        if (lookback.HasValue)
        {
            var millis = (long)lookback.Value.TotalMilliseconds;
            return $"*[System[TimeCreated[timediff(@SystemTime) <= {millis}]]]";
        }

        if (start.HasValue || end.HasValue)
        {
            var conditions = new List<string>();
            if (start.HasValue)
                conditions.Add($"@SystemTime>='{start.Value.ToUniversalTime():o}'");
            if (end.HasValue)
                conditions.Add($"@SystemTime<='{end.Value.ToUniversalTime():o}'");
            return $"*[System[TimeCreated[{string.Join(" and ", conditions)}]]]";
        }

        return "*";
    }

    public event Action<int>? OnEventsLoaded;
    public event Action<List<EventLogEntry>>? OnEventBatchLoaded;
    public event Action? OnLoadComplete;

    /// <summary>The standard Windows logs, always read first when loading live events.</summary>
    public static readonly string[] StandardLogNames = { "Application", "System", "Security", "Setup" };

    /// <summary>
    /// Standard logs that could not be read on the last load (e.g. Security without
    /// administrator rights). Empty when every standard log was read.
    /// </summary>
    public IReadOnlyList<string> SkippedLogs { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Every log on this machine that holds events: the standard logs first, then
    /// all other logs (Microsoft-Windows-*/Operational, PowerShell, etc.) that are
    /// non-empty. Analytic/debug logs and logs we can't open are left out.
    /// </summary>
    public static List<string> GetLiveLogNames()
    {
        var names = new List<string>(StandardLogNames);
        var session = EventLogSession.GlobalSession;
        IEnumerable<string> all;
        try { all = session.GetLogNames(); }
        catch { return names; }

        foreach (var name in all.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (StandardLogNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            try
            {
                if ((session.GetLogInformation(name, PathType.LogName).RecordCount ?? 0) == 0) continue;
                using var config = new EventLogConfiguration(name, session);
                if (config.LogType is EventLogType.Administrative or EventLogType.Operational)
                    names.Add(name);
            }
            catch
            {
                // Unreadable or vanished log - not worth surfacing.
            }
        }
        return names;
    }

    /// <summary>
    /// Reads every live log with the given XPath query, newest first within each
    /// log. Standard logs that can't be read are reported via <see cref="SkippedLogs"/>;
    /// failures on other logs are ignored.
    /// </summary>
    private IEnumerable<EventRecord> ReadLiveLogs(string xpath, System.Threading.CancellationToken token = default)
    {
        var skipped = new List<string>();
        SkippedLogs = skipped;
        void Skip(string log)
        {
            if (StandardLogNames.Contains(log)) skipped.Add(log);
        }

        foreach (var logName in GetLiveLogNames())
        {
            if (token.IsCancellationRequested) yield break;

            EventLogReader reader;
            try
            {
                reader = new EventLogReader(new EventLogQuery(logName, PathType.LogName, xpath) { ReverseDirection = true });
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or EventLogException)
            {
                Skip(logName);
                continue;
            }

            using (reader)
            {
                while (!token.IsCancellationRequested)
                {
                    EventRecord? record;
                    try { record = reader.ReadEvent(); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or EventLogException)
                    {
                        Skip(logName);
                        break;
                    }

                    if (record == null) break;
                    yield return record;
                }
            }
        }
    }

    public int CountSystemEvents(TimeSpan? lookback = null, DateTime? start = null, DateTime? end = null)
    {
        var count = 0;
        foreach (var record in ReadLiveLogs(BuildQuery(lookback, start, end)))
        {
            record.Dispose();
            count++;
        }
        return count;
    }

    public void AppendOlderSystemLogs(DateTime olderThan, System.Threading.CancellationToken token)
    {
        // Query events older than olderThan, do NOT clear existing data
        const int batchSize = 100;
        var batch = new List<EventLogEntry>(batchSize);

        foreach (var entry in ReadLiveLogs(BuildQuery(null, null, olderThan), token))
        {
            var logEntry = ConvertToEntry(entry);
            if (logEntry != null)
            {
                _events.Add(logEntry);
                batch.Add(logEntry);
                TrackCounts(logEntry);

                if (batch.Count >= batchSize)
                {
                    OnEventBatchLoaded?.Invoke(batch);
                    batch = new List<EventLogEntry>(batchSize);
                }
            }
        }

        if (batch.Count > 0)
        {
            OnEventBatchLoaded?.Invoke(batch);
        }

        if (!token.IsCancellationRequested)
        {
            OnLoadComplete?.Invoke();
        }
    }

    public void LoadCurrentSystemLogs(TimeSpan? lookback = null, DateTime? start = null, DateTime? end = null)
    {
        _events.Clear();
        _sourceCounts.Clear();
        _processCounts.Clear();
        _userCounts.Clear();
        _computerCounts.Clear();
        _channelCounts.Clear();

        const int batchSize = 100;
        var batch = new List<EventLogEntry>(batchSize);

        foreach (var entry in ReadLiveLogs(BuildQuery(lookback, start, end)))
        {
            var logEntry = ConvertToEntry(entry);
            if (logEntry != null)
            {
                _events.Add(logEntry);
                batch.Add(logEntry);
                TrackCounts(logEntry);

                if (batch.Count >= batchSize)
                {
                    OnEventBatchLoaded?.Invoke(batch);
                    batch = new List<EventLogEntry>(batchSize);
                }
            }

            OnEventsLoaded?.Invoke(_events.Count);
        }

        // Flush any remaining events in the partial batch
        if (batch.Count > 0)
        {
            OnEventBatchLoaded?.Invoke(batch);
        }

        OnLoadComplete?.Invoke();
    }

    public void LoadEtlFile(string filePath)
    {
        // EventLogReader handles .etl files too via PathType.FilePath
        LoadFileViaEventLogReader(filePath);
    }

    public void LoadXmlFile(string filePath)
    {
        _events.Clear();
        _sourceCounts.Clear();
        _processCounts.Clear();
        _userCounts.Clear();
        _computerCounts.Clear();
        _channelCounts.Clear();

        var xmlContent = File.ReadAllText(filePath);

        var doc = new XmlDocument();

        // Wrap a single-event document so SelectNodes works uniformly
        if (!xmlContent.TrimStart().StartsWith("<Events", StringComparison.OrdinalIgnoreCase))
        {
            // Strip XML declaration if present so we can wrap
            var content = xmlContent;
            if (content.TrimStart().StartsWith("<?xml"))
            {
                var endDecl = content.IndexOf("?>");
                if (endDecl >= 0) content = content.Substring(endDecl + 2);
            }
            xmlContent = $"<Events>{content}</Events>";
        }

        doc.LoadXml(xmlContent);

        // Handle the default namespace from the Microsoft event schema
        var nsmgr = new XmlNamespaceManager(doc.NameTable);
        nsmgr.AddNamespace("e", "http://schemas.microsoft.com/win/2004/08/events/event");

        var events = doc.SelectNodes("//e:Event", nsmgr);
        if (events == null || events.Count == 0)
        {
            // Try without namespace
            events = doc.SelectNodes("//Event");
        }

        if (events != null)
        {
            const int batchSize = 100;
            var batch = new List<EventLogEntry>(batchSize);

            foreach (XmlNode node in events)
            {
                var entry = ParseEventXmlNode(node);
                if (entry != null)
                {
                    _events.Add(entry);
                    batch.Add(entry);
                    TrackCounts(entry);

                    if (batch.Count >= batchSize)
                    {
                        OnEventBatchLoaded?.Invoke(batch);
                        batch = new List<EventLogEntry>(batchSize);
                    }
                }
            }

            if (batch.Count > 0)
            {
                OnEventBatchLoaded?.Invoke(batch);
            }
        }

        OnLoadComplete?.Invoke();
    }

    private void LoadFileViaEventLogReader(string filePath)
    {
        _events.Clear();
        _sourceCounts.Clear();
        _processCounts.Clear();
        _userCounts.Clear();
        _computerCounts.Clear();
        _channelCounts.Clear();

        const int batchSize = 100;
        var batch = new List<EventLogEntry>(batchSize);

        foreach (var entry in EventLogFileReader.Read(filePath))
        {
            _events.Add(entry);
            batch.Add(entry);
            TrackCounts(entry);

            if (batch.Count >= batchSize)
            {
                OnEventBatchLoaded?.Invoke(batch);
                batch = new List<EventLogEntry>(batchSize);
            }
        }

        if (batch.Count > 0)
        {
            OnEventBatchLoaded?.Invoke(batch);
        }

        OnLoadComplete?.Invoke();
    }

    public void LoadEvtxFile(string filePath)
    {
        LoadFileViaEventLogReader(filePath);
    }

    public List<EventLogEntry> FilterEvents(
        string? source = null,
        LogLevel? level = null,
        DateTime? startTime = null,
        DateTime? endTime = null,
        string? username = null,
        string? searchTerms = null,
        string? processId = null,
        string? computer = null,
        string? channel = null)
        => EventFilter.Apply(_events, source, level, startTime, endTime, username, searchTerms, processId, computer, channel);

    public List<string> GetAvailableSources() => _sourceCounts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    public List<string> GetAvailableProcesses() => _processCounts.Keys.OrderBy(k => int.TryParse(k, out var n) ? n : int.MaxValue).ToList();
    public List<string> GetAvailableUsers() => _userCounts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    public List<string> GetAvailableComputers() => _computerCounts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    public List<string> GetAvailableChannels() => _channelCounts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    private EventLogEntry? ConvertToEntry(EventRecord record)
    {
        if (record == null) return null;

        try
        {
            LogLevel level;
            if (record.Level != null)
            {
                level = (LogLevel)(byte)record.Level;
            }
            else
            {
                level = LogLevel.Information;
            }

            var username = string.Empty;
            if (record.UserId != null)
            {
                try
                {
                    var sid = new System.Security.Principal.SecurityIdentifier(record.UserId.Value);
                    username = sid.Translate(typeof(System.Security.Principal.NTAccount)).ToString() ?? string.Empty;
                }
                catch { }
            }

            var keywords = record.Keywords > 0 ? string.Join(", ", record.Keywords) : string.Empty;

            return new EventLogEntry
            {
                Id = record.Id,
                Level = level,
                TimeCreated = record.TimeCreated ?? DateTime.Now,
                ProviderName = record.ProviderName ?? "Unknown",
                ProviderGuid = record.ProviderId?.ToString() ?? string.Empty,
                Channel = record.LogName ?? string.Empty,
                TaskName = record.TaskDisplayName ?? string.Empty,
                Keywords = keywords,
                Username = username,
                Message = GetMessage(record),
                Xml = GetXml(record),
                ProcessId = record.ProcessId ?? 0,
                ThreadId = record.ThreadId ?? 0,
                Computer = record.MachineName ?? Environment.MachineName,
                IsSystemLog = true
            };
        }
        catch
        {
            return null;
        }
    }

    private string GetMessage(EventRecord record)
    {
        try
        {
            return record.FormatDescription() ?? "No description available";
        }
        catch
        {
            return "No description available";
        }
    }

    private string GetXml(EventRecord record)
    {
        try
        {
            return record.ToXml();
        }
        catch
        {
            return string.Empty;
        }
    }

    private void ParseEvtxXmlOutput(string output)
    {
        try
        {
            // Wrap in a root element if not already wrapped
            if (!output.TrimStart().StartsWith("<Events"))
            {
                output = $"<Events>{output}</Events>";
            }

            var doc = new XmlDocument();
            doc.LoadXml(output);

            var events = doc.SelectNodes("//Event");
            if (events != null)
            {
                foreach (XmlNode node in events)
                {
                    var entry = ParseEventXmlNode(node);
                    if (entry != null)
                    {
                        _events.Add(entry);
                        TrackCounts(entry);
                    }
                }
            }
        }
        catch { }
    }

    private EventLogEntry? ParseEventXmlNode(XmlNode node)
    {
        if (node == null) return null;

        try
        {
            var idNode = node.SelectSingleNode("System/EventID");
            var id = idNode?.InnerText ?? "0";
            var levelNode = node.SelectSingleNode("System/Level");
            var level = levelNode != null && int.TryParse(levelNode.InnerText, out var levelVal) ? (LogLevel)levelVal : LogLevel.Information;
            var timeNode = node.SelectSingleNode("System/TimeCreated");
            var time = timeNode?.Attributes?["SystemTime"]?.Value;
            var providerNode = node.SelectSingleNode("System/Provider");
            var provider = providerNode?.Attributes?["Name"]?.Value ?? "Unknown";
            var providerGuid = providerNode?.Attributes?["Guid"]?.Value ?? string.Empty;
            var channel = node.SelectSingleNode("System/Channel")?.InnerText ?? string.Empty;
            var task = node.SelectSingleNode("System/Task")?.InnerText ?? string.Empty;
            var keywords = node.SelectSingleNode("System/Keywords")?.InnerText ?? string.Empty;
            var userNode = node.SelectSingleNode("System/Security")?.Attributes?["UserID"]?.Value;
            var messageNode = node.SelectSingleNode("RenderingInfo/Message");
            var message = messageNode?.InnerText ?? string.Empty;

            var username = GetUsernameFromSid(userNode);

            return new EventLogEntry
            {
                Id = int.TryParse(id, out var idVal) ? idVal : 0,
                Level = level,
                TimeCreated = DateTime.TryParse(time, out var dt) ? dt : DateTime.Now,
                ProviderName = provider,
                ProviderGuid = providerGuid,
                Channel = channel,
                TaskName = task,
                Keywords = keywords,
                Username = username,
                Message = message,
                Xml = node.OuterXml,
                ProcessId = 0,
                ThreadId = 0,
                Computer = Environment.MachineName,
                IsSystemLog = false
            };
        }
        catch
        {
            return null;
        }
    }

    private string GetUsernameFromSid(string? sid)
    {
        if (string.IsNullOrEmpty(sid)) return string.Empty;

        try
        {
            var securityIdentifier = new System.Security.Principal.SecurityIdentifier(sid);
            return securityIdentifier.Translate(typeof(System.Security.Principal.NTAccount)).ToString() ?? string.Empty;
        }
        catch
        {
            return sid ?? string.Empty;
        }
    }
}
