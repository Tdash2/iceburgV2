// NuGet: SSH.NET (Renci.SshNet)
// Target: .NET 8. Add this class to the ICEBURG backend and register it as a singleton.
// Device credentials should come from ICEBURG's existing Device record/secrets store.

using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using ConnectionInfo = Renci.SshNet.ConnectionInfo;

namespace Iceburg.Conversion.Biamp.Tesira;

public sealed record TesiraDeviceOptions(string Id, string Name, string Host,
    string Username, string Password, int Port = 22);

public sealed record TesiraCommandResult(bool Ok, string Response, string? Error = null);
public sealed record TesiraValue(string PublishToken, JsonElement Value, DateTimeOffset ReceivedAt);
public sealed record TesiraSubscription(
    string Instance,
    string Attribute,
    int? Channel);

/// <summary>
/// One persistent SSH/TTP session per Tesira DSP. TTP subscriptions are session-scoped,
/// so keep this connection alive while the DSP is in use.
/// </summary>
public sealed class TesiraClient : IDisposable
{
    private readonly TesiraDeviceOptions _options;
    private readonly SshClient _ssh;
    private ShellStream? _shell;
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly ConcurrentDictionary<string, Action<TesiraValue>> _subscribers = new();
    private readonly ConcurrentDictionary<string, TesiraSubscription>
    _subscriptionMap = new();

    private readonly ConcurrentDictionary<
        (string Instance, string Attribute, int? Channel),
        TesiraValue> _valueCache = new();

    private readonly ConcurrentDictionary<
    (string Instance, string Attribute, int? Channel),
    SemaphoreSlim> _subscriptionLocks = new();


    private readonly StringBuilder _pumpBuffer = new();
    private readonly CancellationTokenSource _pumpCts = new();
    private Task? _pump;
    private bool _disposed;

    public string Id => _options.Id;
    public event Action<TesiraValue>? ValueReceived;

    public TesiraClient(TesiraDeviceOptions options)
    {
        _options = options;


        if (string.IsNullOrWhiteSpace(options.Username))
            throw new InvalidOperationException( $"Tesira device {options.Id} has no SSH username.");

        var keyboardAuth =
            new KeyboardInteractiveAuthenticationMethod(options.Username);

        keyboardAuth.AuthenticationPrompt += (sender, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                // Protected DSP: respond with the database password.
                // Unprotected DSP: leave the response empty.
                prompt.Response = options.Password ?? "";
            }
        };

        AuthenticationMethod authentication = keyboardAuth;

        var connectionInfo = new ConnectionInfo(
            options.Host,
            options.Port,
            options.Username,
            authentication)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };

        _ssh = new SshClient(connectionInfo)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15)
        };
    }
    public bool IsConnected => _ssh.IsConnected && _shell is not null;
    public JsonElement? GetCachedValue(string instance,string attribute,int? channel = null)
    {
        var key = (instance, attribute, channel);

        if (_valueCache.TryGetValue(key, out var cached))
            return cached.Value.Clone();

        return null;
    }
    public async Task<TesiraCommandResult> EnsureSubscribedAsync(string instance,string attribute,int? channel = null, int rateMs = 60,CancellationToken ct = default)
    {
        var key = (instance, attribute, channel);

        var subscriptionLock = _subscriptionLocks.GetOrAdd(
            key, _ => new SemaphoreSlim(1, 1));

        await subscriptionLock.WaitAsync(ct);

        try
        {
            if (HasSubscription(instance, attribute, channel))
                return new TesiraCommandResult(true, "Already subscribed.");

            // Generate a stable token for this control.
            var token = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(
                        $"{Id}|{instance}|{attribute}|{channel}")));

            return await SubscribeAsync(
                instance,
                attribute,
                token,
                channel,
                rateMs,
                ct);
        }
        finally
        {
            subscriptionLock.Release();
        }
    }
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        await _io.WaitAsync(ct);

        try
        {
            if (IsConnected) return;

            CloseTransport();

            _ssh.Connect();
            _shell = _ssh.CreateShellStream(
                "xterm", 120, 40, 800, 600, 4096);

            await Task.Delay(250, ct);
            DrainAvailable();

            // Initialize TTP before starting the subscription pump.
            var sessionResult = await SendCoreAsync(
                "SESSION set verbose true", ct);

            if (!sessionResult.Ok)
            {
                CloseTransport();
                throw new InvalidOperationException(
                    "Could not initialize Tesira TTP session: " +
                    sessionResult.Response + " " + sessionResult.Error);
            }

            // Start the pump only after initialization has completed.
            if (_pump is null || _pump.IsCompleted)
            {
                _pump = Task.Run(
                    () => PumpAsync(_pumpCts.Token),
                    CancellationToken.None);
            }
        }
        catch
        {

        }
        finally
        {
            _io.Release();
        }
    }

    public async Task<TesiraCommandResult> GetAsync(string instance, string attribute,
        int? channel = null, CancellationToken ct = default) =>
        await ExecuteAsync(Build(instance, "get", attribute, channel), ct);

    public async Task<TesiraCommandResult> SetAsync(string instance, string attribute,
        string value, int? channel = null, CancellationToken ct = default) =>
        await ExecuteAsync(Build(instance, "set", attribute, channel, value), ct);

    public async Task<TesiraCommandResult> ToggleAsync(string instance, string attribute,
        int? channel = null, CancellationToken ct = default) =>
        await ExecuteAsync(Build(instance, "toggle", attribute, channel), ct);

    public async Task<TesiraCommandResult> SubscribeAsync(string instance,string attribute,string token,int? channel = null,int rateMs = 100,CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("A publish token is required.");

        if (rateMs < 100)
            throw new ArgumentOutOfRangeException(
                nameof(rateMs), "Use 100 ms or greater.");

        ValidateToken(token, nameof(token));

        // Remember which control this token belongs to.
        _subscriptionMap[token] = new TesiraSubscription(
            instance, attribute, channel);

        _subscribers[token] = _ => { };

        var result = await ExecuteAsync(
            Build(instance, "subscribe", attribute, channel, token, rateMs),
            ct);

        if (!result.Ok)
        {
            _subscriptionMap.TryRemove(token, out _);
            _subscribers.TryRemove(token, out _);
        }

        return result;
    }

    public async Task<TesiraCommandResult> UnsubscribeAsync(string instance,string attribute,string token,int? channel = null,CancellationToken ct = default)
    {
        var result = await ExecuteAsync(
            Build(instance, "unsubscribe", attribute, channel, token),
            ct);

        if (result.Ok)
        {
            _subscribers.TryRemove(token, out _);
            _subscriptionMap.TryRemove(token, out _);
        }

        return result;
    }
    public void RegisterSubscriptionHandler(string token, Action<TesiraValue> handler) =>
        _subscribers[token] = handler;

    public async Task<TesiraCommandResult> ExecuteAsync(string command, CancellationToken ct = default)
    {
        await ConnectAsync(ct);
        await _io.WaitAsync(ct);
        try { return await SendCoreAsync(command, ct); }
        finally { _io.Release(); }
    }

    private readonly SemaphoreSlim _commandLock = new(1, 1);

    private async Task<TesiraCommandResult> SendCoreAsync(
        string command,
        CancellationToken ct)
    {
        await _commandLock.WaitAsync(ct);

        try
        {
            if (_shell is null || !_ssh.IsConnected)
            {
                //throw new InvalidOperationException("Tesira SSH is disconnected.");
                return new(
                false,

                "Tesira SSH is disconnected");
            }


            _shell.Write(command + "\n");
            _shell.Flush();

            var response = new StringBuilder();
            var deadline = DateTime.UtcNow.AddSeconds(4);

            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();

                if (_shell.DataAvailable)
                {
                    var chunk = _shell.Read();
                    response.Append(chunk);

                    var current = response.ToString();


                    // Wait for the TTP response terminator.
                    if (Regex.IsMatch(
                        current,
                        @"(?m)(\+OK|-ERR)(?:[^\r\n]*)"))
                    {
                        return ResultFrom(current);
                    }
                }

                await Task.Delay(20, ct);
            }

            var timedOutResponse = response.ToString();

            CloseTransport();

            return new(
                false,
                timedOutResponse,
                "Timed out waiting for a Tesira TTP response. " +
                "The SSH session was closed and will reconnect " +
                "on the next command.");
        }
        catch (OperationCanceledException)
        {
            // A command may already have been sent.
            // Don't leave its response in the shared SSH stream.
            CloseTransport();
            throw;
        }
        finally
        {
            _commandLock.Release();
        }
    }


    private async Task PumpAsync(CancellationToken ct)
    {
        // This is the only background reader. It takes the same semaphore as
        // SendCoreAsync, so it can never consume a command's +OK/-ERR response.
        while (!ct.IsCancellationRequested)
        {
            var readAny = false;
            try
            {
                await _io.WaitAsync(ct);
                try
                {
                    if (_shell is not null && _ssh.IsConnected && _shell.DataAvailable)
                    {
                        var chunk = _shell.Read();
                        if (!string.IsNullOrEmpty(chunk))
                        {
                            readAny = true;
                            _pumpBuffer.Append(chunk);

                            while (true)
                            {
                                var buffered = _pumpBuffer.ToString();
                                var newline = buffered.IndexOf('\n');
                                if (newline < 0) break;

                                var line = buffered[..newline].TrimEnd('\r');
                                _pumpBuffer.Remove(0, newline + 1);
                                ProcessSubscriptionLine(line);
                            }
                            }
                    }
                }
                finally
                {
                    _io.Release();
                }

                if (!readAny)
                    await Task.Delay(25, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct);
            }
        }
    }

    private void ProcessSubscriptionLine(string line)
    {
        var match = Regex.Match(
            line,
            @"^!\s*""publishToken"":""(?<token>[^""]+)""\s*,?\s*""value"":(?<value>.*)$");

        if (!match.Success)
            return;

        var token = match.Groups["token"].Value;

        if (!_subscriptionMap.TryGetValue(token, out var subscription))
            return;

        if (!_subscribers.TryGetValue(token, out var handler))
            return;

        var raw = match.Groups["value"].Value.Trim();

        try
        {
            using var doc = JsonDocument.Parse(NormalizeTtpValue(raw));

            var item = new TesiraValue(
                token,
                doc.RootElement.Clone(),
                DateTimeOffset.UtcNow);

            // Save the latest value for this exact control.
            var key = (
                subscription.Instance,
                subscription.Attribute,
                subscription.Channel);

            _valueCache[key] = item;

            // Notify any registered handler.
            try
            {
                handler(item);
            }
            catch
            {
                // A handler failure must not interrupt subscription processing.
            }

            try
            {
                ValueReceived?.Invoke(item);
            }
            catch
            {
                // A listener failure must not interrupt subscription processing.
            }
        }
        catch
        {
            // Ignore malformed notifications and retain the session.
        }
    }

    private static string NormalizeTtpValue(string raw)
    {
        // TTP arrays use whitespace-separated values rather than JSON commas.
        if (raw.StartsWith("[") && raw.EndsWith("]"))
            return "[" + Regex.Replace(raw[1..^1].Trim(), @"\s+", ",") + "]";
        if (raw == "true" || raw == "false" || double.TryParse(raw, NumberStyles.Float,
            CultureInfo.InvariantCulture, out _)) return raw;
        return JsonSerializer.Serialize(raw);
    }

    private static TesiraCommandResult ResultFrom(string response)
    {
        var error = Regex.Match(response, @"-ERR\s*(?<error>[^\r\n]*)");
        return error.Success
            ? new(false, response, error.Groups["error"].Value.Trim())
            : new(true, response);
    }

    private static string Build(string instance, string command, string attribute,
        int? channel = null, params object[] tail)
    {
        ValidateToken(instance, nameof(instance));
        ValidateToken(attribute, nameof(attribute));
        var parts = new List<string> { QuoteIfNeeded(instance), command, attribute };
        if (channel.HasValue) parts.Add(channel.Value.ToString(CultureInfo.InvariantCulture));
        parts.AddRange(tail.Select(x => x switch
        {
            int i => i.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => QuoteIfNeeded(Convert.ToString(x, CultureInfo.InvariantCulture) ?? "")
        }));
        return string.Join(" ", parts);
    }

    private static string QuoteIfNeeded(string value) =>
        value.Any(char.IsWhiteSpace) ? "\"" + value.Replace("\"", "\\\"") + "\"" : value;

    private static void ValidateToken(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\n') || value.Contains('\r'))
            throw new ArgumentException("Invalid TTP " + name + ".");
    }

    public bool HasSubscription(
    string instance,
    string attribute,
    int? channel = null)
    {
        return _subscriptionMap.Values.Any(s =>
            s.Instance == instance &&
            s.Attribute == attribute &&
            s.Channel == channel);
    }
    private void CloseTransport()
    {
        try { _shell?.Dispose(); } catch { }
        _shell = null;
        try
        {
            if (_ssh.IsConnected)
                _ssh.Disconnect();
        }
        catch { }
        _pumpBuffer.Clear();
    }

    private void DrainAvailable()
    {
        while (_shell?.DataAvailable == true) _shell.Read();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TesiraClient));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pumpCts.Cancel();
        try { _pump?.Wait(TimeSpan.FromSeconds(2)); } catch { }

        // Wait for any in-flight command before disposing its SSH stream.
        _io.Wait();
        try
        {
            CloseTransport();
            _ssh.Dispose();
        }
        finally
        {
            _io.Release();
        }

        _pumpCts.Dispose();
        // Leave _io undisposed so a late cancellation unwind cannot race disposal.
    }
}
