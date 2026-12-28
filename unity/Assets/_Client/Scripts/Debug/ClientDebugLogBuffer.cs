using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

/// <summary>Bounded, memory-only log history with suppression of recognized sensitive patterns.</summary>
public sealed class ClientDebugLogBuffer
{
    public readonly struct Entry
    {
        public readonly string Message;
        public readonly LogType Type;
        public readonly DateTime Time;
        public Entry(string message, LogType type, DateTime time) { Message = message; Type = type; Time = time; }
    }

    private static readonly Regex Sensitive = new Regex(
        @"(?i)(password|passwd|token|authorization|bearer|secret|sessionid|userid|email|cookie|\[BotClient\]|Party invite from)",
        RegexOptions.CultureInvariant);
    private static readonly Regex Email = new Regex(@"[\w.+-]{1,128}@[\w.-]{1,128}\.[a-zA-Z]{2,}", RegexOptions.CultureInvariant);
    private readonly Queue<Entry> _entries = new Queue<Entry>();
    private readonly int _capacity;
    public int Version { get; private set; }
    public int Count => _entries.Count;

    public ClientDebugLogBuffer(int capacity = 500)
    {
        if (capacity < 1 || capacity > 5000) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public void Add(string message, LogType type)
    {
        if (_entries.Count == _capacity) _entries.Dequeue();
        _entries.Enqueue(new Entry(Sanitize(message), type, DateTime.Now));
        Version++;
    }

    public void Clear() { _entries.Clear(); Version++; }

    public Entry[] Snapshot(string query, bool warningsOnly)
    {
        var result = new List<Entry>();
        foreach (Entry entry in _entries)
        {
            if (warningsOnly && entry.Type == LogType.Log) continue;
            if (!string.IsNullOrEmpty(query) && entry.Message.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
            result.Add(entry);
        }
        return result.ToArray();
    }

    public static string Sanitize(string message)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        // Bound work before regex matching as well as bounding the retained history.
        bool truncated = message.Length > 2048;
        if (truncated) message = message.Substring(0, 2048);
        // Whole-line suppression also handles quoted/multiline credential values.
        if (Sensitive.IsMatch(message) || (message.IndexOf('@') >= 0 && Email.IsMatch(message)))
            return "[認証・個人情報に関連するログ本文を非表示]";
        return truncated ? message + " …" : message;
    }
}
