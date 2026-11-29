
using System.Collections.Concurrent;
using System.Reflection;
using Iceburg.Database;

namespace Iceburg.Conversion.Biamp.Tesira;

public sealed record TesiraSetRequest(string Instance, string Attribute, string Value, int? Channel);
public sealed record TesiraControlRequest(string Instance, string Attribute, int? Channel);
public sealed record TesiraSubscribeRequest(string Instance, string Attribute, string Token, int? Channel, int? RateMs);

public interface ITesiraClientFactory
{
    Task<TesiraClient> GetAsync(string deviceId, CancellationToken ct = default);
}

public sealed class TesiraClientFactory : ITesiraClientFactory, IDisposable
{
    private sealed record ClientEntry(
        string Host,
        string Username,
        string? Password,
        int Port,
        TesiraClient Client);

    private readonly ConcurrentDictionary<string, ClientEntry> _clients = new();

    public Task<TesiraClient> GetAsync(
        string deviceId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("A device ID is required.", nameof(deviceId));

        // Always retrieve the latest device configuration.
        var device = Database.Database.GetDevice(deviceId)
            ?? throw new InvalidOperationException(
                "No ICEBURG device found for ID " + deviceId + ".");

        var type = Read(device, "Type", "DeviceType", "type", "deviceType");

        if (!string.Equals(type, "15", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(type, "biamp", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(type, "tesira", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The selected ICEBURG device is not a Biamp Tesira (Type 15).");
        }

        var host = Read(device, "IpAddress", "IP", "ip", "Host", "Address");
        var username = Read(device, "Username", "UserName", "username", "user");
        var password = Read(device, "Password", "password", "Pass");

        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException("Tesira device IP/host is not configured.");

        if (string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("Tesira SSH username is not configured.");

        var name = Read(device, "Name", "name", "DeviceName") ?? deviceId;

        var portText = Read(device, "SshPort", "SSHPort", "Port", "port");

        var port = int.TryParse(portText, out var parsedPort) &&
                   parsedPort is > 0 and <= 65535
            ? parsedPort
            : 22;

        // Check whether the cached connection configuration has changed.
        var client = _clients.AddOrUpdate(
            deviceId,

            // No existing client: create one.
            _ => new ClientEntry(
                host,
                username,
                password,
                port,
                new TesiraClient(
                    new TesiraDeviceOptions(
                        deviceId, name, host, username, password, port))),

            // Existing client: reuse it if configuration matches.
            (_, existing) =>
            {
                if (existing.Host == host &&
                    existing.Username == username &&
                    existing.Password == password &&
                    existing.Port == port)
                {
                    return existing;
                }

                // Configuration changed: replace the client.
                existing.Client.Dispose();

                return new ClientEntry(
                    host,
                    username,
                    password,
                    port,
                    new TesiraClient(
                        new TesiraDeviceOptions(
                            deviceId, name, host, username, password, port)));
            });

        return Task.FromResult(client.Client);
    }

    private static string? Read(object source, params string[] names)
    {
        foreach (var name in names)
        {
            var property = source.GetType().GetProperty(
                name,
                BindingFlags.Public |
                BindingFlags.Instance |
                BindingFlags.IgnoreCase);

            var value = property?.GetValue(source);

            if (value is not null &&
                !string.IsNullOrWhiteSpace(Convert.ToString(value)))
            {
                return Convert.ToString(value);
            }
        }

        return null;
    }

    public void Dispose()
    {
        foreach (var entry in _clients.Values)
            entry.Client.Dispose();

        _clients.Clear();
    }
}
