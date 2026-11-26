using System.Security.Cryptography;
using System.Text;

namespace MailServer.Smtp;

public sealed record DevelopmentInboxRun(Guid Id, string Address, string Key, DateTimeOffset ExpiresAt);

public sealed record DevelopmentInboxMessage(int Sequence, string EnvelopeFrom, string Subject, string? Text,
    string? Html, IReadOnlyList<string> AttachmentNames, bool Truncated, DateTimeOffset ReceivedAt);

public enum DevelopmentInboxReadStatus { Found, Empty, Missing, Busy }

public sealed record DevelopmentInboxRead(DevelopmentInboxReadStatus Status, DevelopmentInboxMessage? Message = null);

public sealed class DevelopmentInboxStore(TimeProvider clock)
{
    private const int MaximumInboxes = 32;
    private const int MaximumMessages = 16;
    private const int MaximumWaiters = 4;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Inbox> _inboxes = [];

    private sealed class Inbox(DevelopmentInboxRun run)
    {
        public DevelopmentInboxRun Run { get; } = run;
        public List<DevelopmentInboxMessage> Messages { get; } = [];
        public TaskCompletionSource Changed { get; private set; } = NewSignal();
        public int Waiters { get; set; }

        public void Signal()
        {
            Changed.TrySetResult();
            Changed = NewSignal();
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public DevelopmentInboxRun? Create(TimeSpan lifetime)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            RemoveExpired(now);
            if (_inboxes.Count >= MaximumInboxes) return null;
            var address = $"run-{Guid.NewGuid():N}@inbox.test";
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var run = new DevelopmentInboxRun(Guid.NewGuid(), address, key, now + lifetime);
            _inboxes.Add(run.Id, new Inbox(run));
            return run;
        }
    }

    internal Guid? ResolveRecipient(string address)
    {
        lock (_gate)
        {
            RemoveExpired(clock.GetUtcNow());
            return _inboxes.Values.FirstOrDefault(x => x.Run.Address.Equals(address, StringComparison.OrdinalIgnoreCase))?.Run.Id;
        }
    }

    internal bool TryAppend(Guid id, DevelopmentInboxMessage message)
    {
        lock (_gate)
        {
            RemoveExpired(clock.GetUtcNow());
            if (!_inboxes.TryGetValue(id, out var inbox) || inbox.Messages.Count >= MaximumMessages) return false;
            inbox.Messages.Add(message with { Sequence = inbox.Messages.Count + 1, ReceivedAt = clock.GetUtcNow() });
            inbox.Signal();
            return true;
        }
    }

    public bool Delete(Guid id, string key)
    {
        lock (_gate)
        {
            RemoveExpired(clock.GetUtcNow());
            if (!_inboxes.TryGetValue(id, out var inbox) || !HasKey(inbox, key)) return false;
            _inboxes.Remove(id);
            inbox.Signal();
            return true;
        }
    }

    public async Task<DevelopmentInboxRead> ReadAsync(Guid id, string key, int after, TimeSpan wait, CancellationToken token)
    {
        Inbox? waiting = null;
        var deadline = clock.GetUtcNow() + wait;
        try
        {
            while (true)
            {
                Task changed;
                TimeSpan remaining;
                lock (_gate)
                {
                    var now = clock.GetUtcNow();
                    RemoveExpired(now);
                    if (!_inboxes.TryGetValue(id, out var inbox) || !HasKey(inbox, key))
                        return new(DevelopmentInboxReadStatus.Missing);
                    if (after < inbox.Messages.Count)
                        return new(DevelopmentInboxReadStatus.Found, inbox.Messages[after]);
                    remaining = (inbox.Run.ExpiresAt < deadline ? inbox.Run.ExpiresAt : deadline) - now;
                    if (remaining <= TimeSpan.Zero) return new(DevelopmentInboxReadStatus.Empty);
                    if (waiting is null)
                    {
                        if (inbox.Waiters >= MaximumWaiters) return new(DevelopmentInboxReadStatus.Busy);
                        waiting = inbox;
                        inbox.Waiters++;
                    }
                    changed = inbox.Changed.Task;
                }
                try { await changed.WaitAsync(remaining, clock, token); }
                catch (TimeoutException) { } // Recheck for a concurrent arrival or expiration.
            }
        }
        finally
        {
            if (waiting is not null)
                lock (_gate) waiting.Waiters--;
        }
    }

    internal void SweepExpired()
    {
        lock (_gate) RemoveExpired(clock.GetUtcNow());
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var (id, inbox) in _inboxes)
        {
            if (inbox.Run.ExpiresAt > now) continue;
            _inboxes.Remove(id);
            inbox.Signal();
        }
    }

    private static bool HasKey(Inbox inbox, string key) => key.Length == inbox.Run.Key.Length
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes(inbox.Run.Key));
}
