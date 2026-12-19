using System.Text.Json;
using System.IO.Pipes;
using System.Security.Principal;
using System.Security.AccessControl;
using HostAgent.Core.Models.Remediation;

namespace HostAgent.Infrastructure.Dashboard;

public enum ServiceActionReceiptOutcome { NotPerformed, HelperResult }

public sealed record ServiceActionReceipt(
    int SchemaVersion,
    Guid RequestId,
    HelperOperation Action,
    string Alias,
    string ServiceName,
    Guid HelperRequestId,
    ServiceActionReceiptOutcome Outcome,
    HelperResult? HelperResult,
    DateTimeOffset RecordedAtUtc,
    DateTimeOffset? CompletedAtUtc)
{
    public const int CurrentSchemaVersion = 2;
    public const int MaximumMessageBytes = 8192;

    public bool Matches(Guid requestId, HelperOperation action, string alias, DateTimeOffset requestStartedAtUtc,
        DateTimeOffset receiptReceivedAtUtc) =>
        SchemaVersion == CurrentSchemaVersion && RequestId != Guid.Empty && RequestId == requestId
        && HelperRequestId == requestId && Action == action && Alias == alias
        && !string.IsNullOrWhiteSpace(ServiceName) && ServiceName.Length <= 128
        && ServiceName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
        && Enum.IsDefined(Outcome)
        && RecordedAtUtc >= requestStartedAtUtc && RecordedAtUtc <= receiptReceivedAtUtc
        && (Outcome switch
        {
            ServiceActionReceiptOutcome.NotPerformed => HelperResult is null && CompletedAtUtc is null,
            ServiceActionReceiptOutcome.HelperResult => HelperResult is { } result && Enum.IsDefined(result)
                && CompletedAtUtc is { } completedAtUtc && completedAtUtc >= requestStartedAtUtc
                && completedAtUtc <= RecordedAtUtc,
            _ => false
        });

    public static bool TryParse(ReadOnlySpan<byte> message, out ServiceActionReceipt? receipt)
    {
        receipt = null;
        if (message.Length is 0 or > MaximumMessageBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(message.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.EnumerateObject().Count() != 10
                || new[] { "SchemaVersion", "RequestId", "Action", "Alias", "ServiceName", "HelperRequestId", "Outcome", "HelperResult", "RecordedAtUtc", "CompletedAtUtc" }
                    .Any(name => !document.RootElement.TryGetProperty(name, out _))) return false;
            receipt = JsonSerializer.Deserialize<ServiceActionReceipt>(message);
            return receipt is not null;
        }
        catch (JsonException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}

public static class ServiceActionReceiptClient
{
    internal const PipeAccessRights RequiredAccessRights = PipeAccessRights.ReadData | PipeAccessRights.WriteData;

    public static async ValueTask SendAsync(string pipeName, ServiceActionReceipt receipt, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        if (bytes.Length is 0 or > ServiceActionReceipt.MaximumMessageBytes) return;
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName,
                RequiredAccessRights, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification, HandleInheritability.None);
            await client.ConnectAsync(5000, token).ConfigureAwait(false);
            await client.WriteAsync(bytes, token).ConfigureAwait(false);
            await client.FlushAsync(token).ConfigureAwait(false);
            using var acknowledgementTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            acknowledgementTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var acknowledgement = new byte[16];
            try
            {
                await client.ReadExactlyAsync(acknowledgement, acknowledgementTimeout.Token).ConfigureAwait(false);
                if (!acknowledgement.AsSpan().SequenceEqual(receipt.RequestId.ToByteArray()))
                    throw new IOException("service_receipt_acknowledgement_invalid");
            }
            finally { Array.Clear(acknowledgement); }
        }
        finally { Array.Clear(bytes); }
    }
}
