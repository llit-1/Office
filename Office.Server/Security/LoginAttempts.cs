using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Office.Server.Security
{
    /// <summary>
    /// Счётчик неудачных входов по логину или адресу: перебор пароля упирается в паузу портала,
    /// а не уходит пачкой запросов в AD.
    /// </summary>
    public sealed class LoginAttempts(int maxFailures = LoginAttempts.MaxFailures)
    {
        public const int MaxFailures = 5;
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
        private const int CleanupThreshold = 10_000;

        /// <summary>С одного адреса (офис за NAT) ошибается много людей, поэтому порог выше, чем у логина.</summary>
        public const int MaxFailuresPerAddress = 30;

        public static LoginAttempts Shared { get; } = new();
        public static LoginAttempts SharedByAddress { get; } = new(MaxFailuresPerAddress);

        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        private sealed record Entry(int Failures, DateTime FirstFailureUtc);

        /// <summary>«DOMAIN\user», «user@domain» и «user» — один и тот же счётчик.</summary>
        public static string Key(string login)
        {
            var key = login.Trim().ToLowerInvariant();
            var slash = key.LastIndexOf('\\');
            if (slash >= 0)
                key = key[(slash + 1)..];
            var at = key.IndexOf('@');
            return at > 0 ? key[..at] : key;
        }

        /// <summary>
        /// Ключ счётчика по адресу клиента. Портал стоит за прокси (IIS ARR): соединение приходит из внутренней сети,
        /// а клиента прокси дописывает последним в X-Forwarded-For. Начало заголовка присылает сам клиент, ему не верим.
        /// null: клиента от прокси не отличить, не считаем, иначе чужие ошибки поставили бы на паузу всех сотрудников.
        /// </summary>
        public static string? AddressKey(IPAddress? connection, string? forwardedFor)
        {
            if (connection is null)
                return null;

            var address = Unmap(connection);
            if (IsInternal(address))
            {
                // ARR пишет адрес вместе с портом: 203.0.113.7:51234
                var last = forwardedFor?.Split(',')[^1].Trim();
                if (string.IsNullOrEmpty(last) || !IPEndPoint.TryParse(last, out var client))
                    return null;
                address = Unmap(client.Address);
                if (IPAddress.IsLoopback(address))
                    return null;
            }

            // Абоненту IPv6 достаётся вся сеть /64: перебирать её адреса ничего не стоит.
            return address.AddressFamily == AddressFamily.InterNetworkV6
                ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
                : address.ToString();
        }

        private static IPAddress Unmap(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        private static bool IsInternal(IPAddress address)
        {
            if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal)
                return true;
            return address.GetAddressBytes() is [var a, var b, _, _]
                && (a == 10 || (a == 172 && b is >= 16 and <= 31) || (a == 192 && b == 168));
        }

        /// <summary>
        /// Занимает попытку до проверки пароля, иначе пачка одновременных запросов пройдёт раньше первой неудачи.
        /// Возвращает оставшуюся паузу, если попытки кончились. После удачного входа попытку вернуть: Reset или Release.
        /// </summary>
        public TimeSpan? TryTake(string login, DateTime nowUtc)
        {
            var key = Key(login);
            while (true)
            {
                // Отказ попытку не расходует: иначе возврат чужой попытки не снял бы паузу.
                if (BlockedFor(login, nowUtc) is TimeSpan wait)
                    return wait;

                Cleanup(nowUtc);
                if (!_entries.TryGetValue(key, out var entry))
                {
                    if (_entries.TryAdd(key, new Entry(1, nowUtc)))
                        return null;
                }
                else if (entry.Failures < maxFailures
                    && _entries.TryUpdate(key, entry with { Failures = entry.Failures + 1 }, entry))
                {
                    return null;
                }
            }
        }

        /// <summary>Возвращает одну занятую попытку, остальные неудачи остаются в счёте.</summary>
        public void Release(string login)
        {
            var key = Key(login);
            while (_entries.TryGetValue(key, out var entry))
            {
                var released = entry.Failures > 1
                    ? _entries.TryUpdate(key, entry with { Failures = entry.Failures - 1 }, entry)
                    : _entries.TryRemove(KeyValuePair.Create(key, entry));
                if (released)
                    return;
            }
        }

        public TimeSpan? BlockedFor(string login, DateTime nowUtc)
        {
            var key = Key(login);
            if (!_entries.TryGetValue(key, out var entry))
                return null;

            var until = entry.FirstFailureUtc + Window;
            if (until <= nowUtc)
            {
                _entries.TryRemove(KeyValuePair.Create(key, entry));
                return null;
            }

            return entry.Failures >= maxFailures ? until - nowUtc : null;
        }

        private void Cleanup(DateTime nowUtc)
        {
            if (_entries.Count <= CleanupThreshold)
                return;
            foreach (var pair in _entries.Where(x => x.Value.FirstFailureUtc + Window <= nowUtc))
                _entries.TryRemove(pair);
        }

        public void Fail(string login, DateTime nowUtc)
        {
            Cleanup(nowUtc);
            _entries.AddOrUpdate(
                Key(login),
                _ => new Entry(1, nowUtc),
                (_, entry) => entry.FirstFailureUtc + Window <= nowUtc
                    ? new Entry(1, nowUtc)
                    : entry with { Failures = entry.Failures + 1 });
        }

        public void Reset(string login) => _entries.TryRemove(Key(login), out _);
    }
}
