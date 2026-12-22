using System.Text.Json;
using MailServer.Domain;

namespace MailServer.Infrastructure;

/// <summary>Shared across workers even when the queue database is unavailable.</summary>
public sealed class DeliveryReceiptStore(FileMessageContentStore storage)
{
    private sealed record Receipt(long JobId, long MessageId, int Attempt, string Response,
        string? Host, string? EnhancedStatus, string? Route);

    private string ReceiptPath(DeliveryJob job) =>
        Path.Combine(storage.CheckRoot(), ".delivery-receipts", $"{job.Id}.json");

    public async Task SaveAsync(DeliveryJob job, DeliveryResult result, CancellationToken token)
    {
        if (!result.Succeeded) throw new ArgumentException("Only confirmed SMTP acceptance can be replayed.", nameof(result));
        var path = ReceiptPath(job);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var receipt = new Receipt(job.Id, job.MessageId, job.Attempts,
                DeliverySessionSummary.SanitizeResponse(result.Response) ?? "250 Accepted",
                result.RemoteHost, result.Diagnostic?.EnhancedStatusCode, result.Diagnostic?.Route);
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, receipt, cancellationToken: token);
                await stream.FlushAsync(token);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public async Task<DeliveryResult?> ReadAsync(DeliveryJob job, CancellationToken token)
    {
        var path = ReceiptPath(job);
        // File.Exists also returns false on permission errors. Fail closed on unreadable receipts.
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var receipt = await JsonSerializer.DeserializeAsync<Receipt>(stream, cancellationToken: token);
            if (receipt is null || receipt.JobId != job.Id || receipt.MessageId != job.MessageId
                || receipt.Attempt < 1 || receipt.Attempt > job.Attempts || receipt.Response is null)
                throw new InvalidDataException("Invalid SMTP acceptance receipt.");
            return DeliveryResult.Success(receipt.Response, receipt.Host,
                new DeliveryDiagnostic("SMTP", SmtpStatusCode: "250", EnhancedStatusCode: receipt.EnhancedStatus,
                    SessionSummary: $"Recovered SMTP acceptance from attempt {receipt.Attempt}.") { Route = receipt.Route });
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Remove(DeliveryJob job) => File.Delete(ReceiptPath(job));
}
