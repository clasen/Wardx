using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace Wardx
{
    static class BufferedAttributes
    {
        public static IReadOnlyDictionary<string, object> Copy(IReadOnlyDictionary<string, object> values)
        {
            if (values == null) return null;
            var copy = new Dictionary<string, object>(values.Count);
            foreach (var pair in values) copy.Add(pair.Key, CopyValue(pair.Value));
            return copy;
        }

        static object CopyValue(object value)
        {
            if (value is Enum member) return EnumNames.Resolve(member);
            if (value is JsonNode node) return CopyValue(node.Native());
            if (value is IReadOnlyDictionary<string, object> map) return Copy(map);
            if (value is IDictionary<string, object> entries)
            {
                var copy = new Dictionary<string, object>(entries.Count);
                foreach (var pair in entries) copy.Add(pair.Key, CopyValue(pair.Value));
                return copy;
            }
            if (value is IDictionary dictionary)
            {
                var copy = new Dictionary<string, object>(dictionary.Count);
                foreach (DictionaryEntry entry in dictionary)
                    copy.Add(Convert.ToString(entry.Key, CultureInfo.InvariantCulture), CopyValue(entry.Value));
                return copy;
            }
            if (value is IEnumerable items && !(value is string))
            {
                var copy = new List<object>();
                foreach (var item in items) copy.Add(CopyValue(item));
                return copy;
            }
            return value;
        }
    }

    public sealed class EventBuffer
    {
        readonly int _max;
        List<EventSample> _buf = new List<EventSample>();

        public EventBuffer(int maxBufferedEvents)
        {
            if (maxBufferedEvents < 1)
            {
                throw new ArgumentException("maxBufferedEvents must be >= 1");
            }
            _max = maxBufferedEvents;
        }

        public int Length => _buf.Count;

        public bool Push(string name, IReadOnlyDictionary<string, object> attrs) => PushOwned(name, BufferedAttributes.Copy(attrs), null);

        internal bool PushOwned(string name, IReadOnlyDictionary<string, object> attrs, ExperimentAssignment assignment)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentException("event name must be a non-empty string");
            }
            if (_buf.Count >= _max) return false;
            _buf.Add(new EventSample(Clock.UnixMs(), name, attrs, assignment));
            return true;
        }

        internal int RemoveWhere(Predicate<EventSample> predicate) => _buf.RemoveAll(predicate);

        public List<EventSample> Swap()
        {
            var sealedBuf = _buf;
            _buf = new List<EventSample>();
            return sealedBuf;
        }
    }

    public readonly struct EventSample
    {
        public readonly long Time;
        public readonly string Name;
        public readonly IReadOnlyDictionary<string, object> Attrs;

        internal readonly ExperimentAssignment Assignment;

        public EventSample(long time, string name, IReadOnlyDictionary<string, object> attrs)
            : this(time, name, attrs, null) { }

        internal EventSample(long time, string name, IReadOnlyDictionary<string, object> attrs, ExperimentAssignment assignment)
        {
            Assignment = assignment;
            Time = time;
            Name = name;
            Attrs = attrs;
        }
    }

    public sealed class LogBuffer
    {
        readonly int _max;
        List<LogSample> _buf = new List<LogSample>();

        public LogBuffer(int maxBufferedLogs)
        {
            if (maxBufferedLogs < 1)
            {
                throw new ArgumentException("maxBufferedLogs must be >= 1");
            }
            _max = maxBufferedLogs;
        }

        public int Length => _buf.Count;

        public bool Push(string level, string message, IReadOnlyDictionary<string, object> attrs)
            => PushOwned(level, message, BufferedAttributes.Copy(attrs));

        internal bool PushOwned(string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            if (!LogLevels.TryParse(level, out var parsed))
            {
                throw new ArgumentException("invalid log level: " + level);
            }
            if (string.IsNullOrEmpty(message))
            {
                throw new ArgumentException("log message must be a non-empty string");
            }
            var entry = new LogSample(Clock.UnixMs(), level, message, attrs);
            if (_buf.Count < _max)
            {
                _buf.Add(entry);
                return true;
            }
            var incomingRank = (int)parsed;
            var victim = -1;
            var victimRank = incomingRank;
            for (int i = 0; i < _buf.Count; i++)
            {
                var rank = LogLevels.Rank(_buf[i].Level);
                if (rank < victimRank)
                {
                    victimRank = rank;
                    victim = i;
                }
            }
            if (victim == -1) return false;
            _buf[victim] = entry;
            return false;
        }

        public List<LogSample> Swap()
        {
            var sealedBuf = _buf;
            _buf = new List<LogSample>();
            return sealedBuf;
        }
    }

    public readonly struct LogSample
    {
        public readonly long Time;
        public readonly string Level;
        public readonly string Message;
        public readonly IReadOnlyDictionary<string, object> Attrs;

        public LogSample(long time, string level, string message, IReadOnlyDictionary<string, object> attrs)
        {
            Time = time;
            Level = level;
            Message = message;
            Attrs = attrs;
        }
    }
}
