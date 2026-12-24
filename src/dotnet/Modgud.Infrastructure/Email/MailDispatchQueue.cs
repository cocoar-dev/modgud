using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Modgud.Infrastructure.Persistence.Tenancy;

namespace Modgud.Infrastructure.Email;

/// <summary>
/// Hands a mail to the background <see cref="MailDispatcher"/>, for endpoints whose
/// response must not depend on whether, or how fast, a mail is sent.
/// <para>In memory on purpose: these mails carry codes and sign-in links, which must not be
/// written to a durable queue in the clear. A mail lost in a crash is requested again by
/// its recipient. Mails without a secret belong in the follow-up outbox.</para>
/// </summary>
public interface IMailDispatchQueue
{
    void Enqueue(string to, EmailTemplate template, Dictionary<string, string> model);
}

public sealed class MailDispatchQueue(ILogger<MailDispatchQueue> logger) : IMailDispatchQueue
{
    public const int Capacity = 10_000;

    internal sealed record Item(string? Realm, string To, EmailTemplate Template, Dictionary<string, string> Model);

    private readonly Channel<Item> _channel = Channel.CreateBounded<Item>(Capacity);
    private int _pending;

    /// <summary>Mails accepted and not yet sent (or given up).</summary>
    public int Pending => Volatile.Read(ref _pending);

    internal ChannelReader<Item> Reader => _channel.Reader;

    public void Enqueue(string to, EmailTemplate template, Dictionary<string, string> model)
    {
        Interlocked.Increment(ref _pending);
        if (_channel.Writer.TryWrite(new Item(TenantContext.CurrentOrNull, to, template, model))) return;

        MarkDone();
        logger.LogError("Mail queue is full or shutting down; a {Template} mail was dropped (realm={Realm})",
            template, TenantContext.CurrentOrNull ?? "-");
    }

    internal void MarkDone() => Interlocked.Decrement(ref _pending);

    internal void Complete() => _channel.Writer.TryComplete();
}

/// <summary>Sends what <see cref="MailDispatchQueue"/> holds. A few sends run at once, so
/// one slow delivery does not hold up the others. On shutdown the queue is emptied first,
/// for as long as the host allows.</summary>
public sealed class MailDispatcher(
    MailDispatchQueue queue,
    IEmailService email,
    ILogger<MailDispatcher> logger) : BackgroundService
{
    private const int Concurrency = 8;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Parallel.ForEachAsync(
                queue.Reader.ReadAllAsync(stoppingToken),
                new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = stoppingToken },
                SendAsync);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (queue.Pending > 0)
                logger.LogWarning("Shutdown: {Count} queued mails were not sent", queue.Pending);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        if (ExecuteTask is { } running)
            await Task.WhenAny(running, Task.Delay(Timeout.Infinite, cancellationToken));
        await base.StopAsync(cancellationToken);
    }

    private async ValueTask SendAsync(MailDispatchQueue.Item item, CancellationToken ct)
    {
        using var realm = item.Realm is null ? null : TenantContext.Enter(item.Realm);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);
        try
        {
            await email.SendTemplatedEmailAsync(item.To, item.Template, item.Model, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Mail servers quote the recipient in their errors; it stays out of the log.
            logger.LogError("A {Template} mail could not be sent (realm={Realm}): {ErrorType}: {Error}",
                item.Template, item.Realm ?? "-", ex.GetType().Name,
                ex.Message.Replace(item.To, "[recipient]", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            queue.MarkDone();
        }
    }
}
