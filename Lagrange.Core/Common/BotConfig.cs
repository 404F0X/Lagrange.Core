using System.Text.Json.Serialization;
using Lagrange.Core.Events.EventArgs;
using Lagrange.Core.Services;

namespace Lagrange.Core.Common;

/// <summary>
/// Configuration for The bot client
/// </summary>
[Serializable]
public class BotConfig
{
    /// <summary>
    /// The protocol for the client, default is Linux
    /// </summary>
    public Protocols Protocol { get; set; } = Protocols.Linux;
    
    public LogLevel LogLevel { get; set; } = LogLevel.Information;

    /// <summary>
    /// Auto reconnect to server when disconnected
    /// </summary>
    public bool AutoReconnect { get; set; } = true;
    
    /// <summary>
    /// Use the IPv6 to connect to server, only if your network support IPv6
    /// </summary>
    public bool UseIPv6Network { get; set; } = false;
    
    /// <summary>
    /// Get optimum server from Tencent MSF server, set to false to use hardcode server
    /// </summary>
    public bool GetOptimumServer { get; set; } = true;

    /// <summary>
    /// The maximum size of the highway block in byte, max 1MB (1024 * 1024 byte)
    /// </summary>
    public uint HighwayChunkSize { get; set; } = 1024 * 1024;
    
    /// <summary>
    /// Highway Uploading Concurrency, if the image failed to send, set this to 1
    /// </summary>
    public uint HighwayConcurrent { get; set; } = 4;
    

    /// <summary>
    /// Refresh the session when the session is about to expire
    /// </summary>
    public bool AutoReLogin { get; set; } = true;

    /// <summary>
    /// The Sign Provider for the bot, if null, the bot will use the default sign provider
    /// </summary>
    public BotSignProvider? SignProvider { get; set; }

    /// <summary>
    /// Custom protocol services loaded when the bot context is created.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<IService> CustomServices { get; init; } = [];

    /// <summary>Optional private diagnostics for failed unsolicited server packets.
    /// Observer failures are ignored and do not affect packet processing.</summary>
    [JsonIgnore]
    public Action<ServerPacketFailureDiagnostic>? ServerPacketFailureObserver { get; init; }

    /// <summary>Optional private copy of the complete decrypted KickNT SSO frame,
    /// observed before protobuf parsing. Observer failures do not affect processing.</summary>
    [JsonIgnore]
    public Action<KickPacketDiagnostic>? KickPacketObserver { get; init; }

    /// <summary>Metadata for every Core event request submitted to the packet transport,
    /// including unsigned commands. This is submission, not socket-send confirmation;
    /// raw SessionBridge requests are observed by their caller. Contains no packet body.</summary>
    [JsonIgnore]
    public Action<OutgoingPacketDiagnostic>? OutgoingPacketObserver { get; init; }

    /// <summary>Optional private copy of every parsed ordinary SSO response or push,
    /// before pending completion or server-packet dispatch. Raw SDK and native-link
    /// replies have their own owners. Observer failures do not affect processing.</summary>
    [JsonIgnore]
    public Action<IncomingPacketDiagnostic>? IncomingPacketObserver { get; init; }

    /// <summary>Optional private WT failure payload after decryption and before
    /// TLV interpretation. Observer failures do not affect login processing.</summary>
    [JsonIgnore]
    public Action<WtLoginFailureDiagnostic>? WtLoginFailureObserver { get; init; }

    /// <summary>Optional private WT login/trans_emp payload before WT encryption.
    /// Observer failures cannot change request generation.</summary>
    [JsonIgnore]
    public Action<WtLoginRequestDiagnostic>? WtLoginRequestObserver { get; init; }

    /// <summary>Optional private serialized SSO and final wire frame for wtlogin.login
    /// and wtlogin.trans_emp only. Observer failures cannot change request generation.</summary>
    [JsonIgnore]
    public Action<WtLoginPacketDiagnostic>? WtLoginPacketObserver { get; init; }

    /// <summary>Inputs for the Windows 9.9.33-52230 response-driven heartbeat.</summary>
    [JsonIgnore]
    public Windows52230HeartbeatOptions Windows52230Heartbeat { get; init; } = new();

    /// <summary>Private account/device storage for Windows 52230 synchronization
    /// cursors and received history. Null keeps this state in memory.</summary>
    [JsonIgnore]
    public string? Windows52230MessageSyncDirectory { get; init; }
}

public readonly record struct Windows52230HeartbeatInputs(
    uint SilenceStatus = 0, uint SilentVersion = 0, uint ProviderValue = 0);

public sealed class Windows52230HeartbeatOptions
{
    /// <summary>Optional corrected Unix-seconds source; defaults to the context's server clock.</summary>
    public Func<ulong>? ServerSeconds { get; init; }

    /// <summary>Read when a one-shot fires, independently of the scheduling-time clock sample.</summary>
    public Func<Windows52230HeartbeatInputs> ReadInputs { get; init; } = () => new();

    /// <summary>
    /// Native signed completion gate, born zero. Its increment producer is not known;
    /// the application may supply a known value. A handled completion resets it to zero.
    /// This is separate from the request's field3 ProviderValue.
    /// </summary>
    public int Counter { get; set; }
}

/// <summary>
/// The Protocol for the client
/// </summary>
[Flags]
public enum Protocols : byte
{
    None         = 0b00000000,
    
    Windows      = 0b00000001,
    MacOs        = 0b00000010,
    Linux        = 0b00000100,
    AndroidPhone = 0b00001000,
    AndroidPad   = 0b00010000,
    AndroidWatch = 0b00100000,
    
    PC           = Windows | MacOs | Linux,
    Android      = AndroidPhone | AndroidPad | AndroidWatch,
    All          = Windows | MacOs | Linux | AndroidPhone | AndroidPad | AndroidWatch,
}
