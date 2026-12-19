using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using HostAgent.Infrastructure.Dashboard;

namespace HostAgent.Desktop;

internal sealed class ServiceActionReceiptChannel : IDisposable
{
    private readonly int _maximumWaitMilliseconds;
    private readonly NamedPipeServerStream _server;
    private readonly SecurityIdentifier _userSid;
    internal string? LastFailure { get; private set; }
    private string _stage = "created";
    public string PipeName { get; }

    private ServiceActionReceiptChannel(string name, NamedPipeServerStream server, SecurityIdentifier userSid, int maximumWaitMilliseconds)
    { PipeName = name; _server = server; _userSid = userSid; _maximumWaitMilliseconds = maximumWaitMilliseconds; }

    public static ServiceActionReceiptChannel Create(TimeSpan? maximumWait = null)
    {
        var maximumWaitMilliseconds = checked((int)(maximumWait ?? TimeSpan.FromMinutes(5)).TotalMilliseconds);
        if (maximumWaitMilliseconds is < 1 or > 300_000) throw new ArgumentOutOfRangeException(nameof(maximumWait));
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User ?? throw new UnauthorizedAccessException();
        var name = "HostAgent.Result." + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(userSid);
        security.AddAccessRule(new PipeAccessRule(userSid,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes | PipeAccessRights.CreateNewInstance,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        var descriptor = security.GetSecurityDescriptorBinaryForm();
        var descriptorHandle = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        SafePipeHandle? pipeHandle = null;
        try
        {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = descriptorHandle.AddrOfPinnedObject(), InheritHandle = false };
            pipeHandle = CreateNamedPipeW("\\\\.\\pipe\\" + name, PipeAccessDuplex | FileFlagOverlapped | FileFlagFirstPipeInstance,
                PipeTypeMessage | PipeReadmodeMessage | PipeRejectRemoteClients | PipeWait, 1,
                ServiceActionReceipt.MaximumMessageBytes + 1, 0, 0, ref attributes);
            if (pipeHandle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var server = new NamedPipeServerStream(PipeDirection.InOut, true, false, pipeHandle);
            server.ReadMode = PipeTransmissionMode.Message;
            pipeHandle = null;
            return new(name, server, userSid, maximumWaitMilliseconds);
        }
        finally
        {
            descriptorHandle.Free();
            pipeHandle?.Dispose();
            Array.Clear(descriptor);
        }
    }

    public async Task<ServiceActionReceipt?> ReceiveAsync(System.Diagnostics.Process child, Guid requestId,
        HostAgent.Core.Models.Remediation.HelperOperation action, string alias, DateTimeOffset requestStartedAtUtc,
        Func<DateTimeOffset> utcNow, CancellationToken token) =>
        await ReceiveCoreAsync(child, (uint)child.Id, _userSid, requestId, action, alias,
            requestStartedAtUtc, utcNow, child.WaitForExitAsync(token), token).ConfigureAwait(false);

    internal Task<ServiceActionReceipt?> ReceiveAsyncForIdentityTest(System.Diagnostics.Process child, uint expectedClientPid,
        SecurityIdentifier expectedClientSid, Guid requestId, HostAgent.Core.Models.Remediation.HelperOperation action,
        string alias, DateTimeOffset requestStartedAtUtc, Func<DateTimeOffset> utcNow, CancellationToken token,
        Task? simulatedChildExit = null) =>
        ReceiveCoreAsync(child, expectedClientPid, expectedClientSid, requestId, action, alias,
            requestStartedAtUtc, utcNow, simulatedChildExit ?? child.WaitForExitAsync(token), token);

    private async Task<ServiceActionReceipt?> ReceiveCoreAsync(System.Diagnostics.Process child, uint expectedClientPid,
        SecurityIdentifier expectedClientSid, Guid requestId, HostAgent.Core.Models.Remediation.HelperOperation action,
        string alias, DateTimeOffset requestStartedAtUtc, Func<DateTimeOffset> utcNow, Task childExitTask,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_maximumWaitMilliseconds);
        try
        {
            _stage = "waiting_connection";
            var connectionTask = _server.WaitForConnectionAsync(timeout.Token);
            var firstCompleted = await Task.WhenAny(connectionTask, childExitTask).ConfigureAwait(false);
            if (firstCompleted == childExitTask && !_server.IsConnected)
            {
                LastFailure = "child_exited_before_receipt";
                return null;
            }
            await connectionTask.ConfigureAwait(false);
            _stage = "validating_client";
            if (!GetNamedPipeClientProcessId(_server.SafePipeHandle, out var clientPid)) { LastFailure = "client_pid_unavailable"; return null; }
            SecurityIdentifier? clientSid = null;
            _server.RunAsClient(() => clientSid = WindowsIdentity.GetCurrent(true)?.User);
            if (!IsExpectedClient(clientPid, expectedClientPid, child.HasExited, clientSid, expectedClientSid)) { LastFailure = "client_identity_mismatch"; return null; }
            var buffer = new byte[ServiceActionReceipt.MaximumMessageBytes + 1];
            try
            {
                _stage = "reading_receipt";
                var count = await _server.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (count is <= 0 or > ServiceActionReceipt.MaximumMessageBytes || !_server.IsMessageComplete) { LastFailure = "message_incomplete"; return null; }
                if (!ServiceActionReceipt.TryParse(buffer.AsSpan(0, count), out var receipt)
                    || !receipt!.Matches(requestId, action, alias, requestStartedAtUtc, utcNow())) { LastFailure = "receipt_invalid"; return null; }
                if (child.HasExited) { LastFailure = "child_exited_before_ack"; return null; }
                var acknowledgement = requestId.ToByteArray();
                try
                {
                    _stage = "sending_ack";
                    await _server.WriteAsync(acknowledgement, timeout.Token).ConfigureAwait(false);
                    await _server.FlushAsync(timeout.Token).ConfigureAwait(false);
                    return receipt;
                }
                finally { Array.Clear(acknowledgement); }
            }
            finally { Array.Clear(buffer); }
        }
        catch (OperationCanceledException) { LastFailure = "timeout_" + _stage; return null; }
        catch (IOException) { LastFailure = "pipe_io_failed"; return null; }
        catch (UnauthorizedAccessException) { LastFailure = "pipe_access_denied"; return null; }
        finally { _server.Dispose(); }
    }

    public void Dispose() => _server.Dispose();

    internal static bool IsExpectedClient(uint clientPid, uint expectedPid, bool childExited,
        SecurityIdentifier? clientSid, SecurityIdentifier expectedSid) =>
        !childExited && expectedPid != 0 && clientPid == expectedPid && clientSid is not null && clientSid.Equals(expectedSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeTypeMessage = 0x00000004;
    private const uint PipeReadmodeMessage = 0x00000002;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private const uint PipeWait = 0x00000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes securityAttributes);
}
