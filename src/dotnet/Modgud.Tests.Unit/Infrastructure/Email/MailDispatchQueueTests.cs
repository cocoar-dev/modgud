using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Modgud.Infrastructure.Email;
using Modgud.Infrastructure.Persistence.Tenancy;

namespace Modgud.Tests.Unit.Infrastructure.Email;

public class MailDispatchQueueTests
{
    private sealed class GatedEmailService(Task gate, string? failFor = null) : IEmailService
    {
        public ConcurrentQueue<(string To, string? Realm)> Sent { get; } = new();

        public async Task SendTemplatedEmailAsync(string to, EmailTemplate template, Dictionary<string, string> model, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            if (to == failFor) throw new InvalidOperationException("mail server unavailable");
            Sent.Enqueue((to, TenantContext.CurrentOrNull));
        }

        public Task SendEmailAsync(string to, string subject, string htmlBody, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SendTemplatedEmailAsync(IReadOnlyList<string> recipients, EmailTemplate template, Dictionary<string, string> model, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static MailDispatchQueue Queue() => new(NullLogger<MailDispatchQueue>.Instance);

    [Fact]
    public async Task Enqueue_does_not_wait_for_the_mail_server_and_each_mail_is_sent_in_its_realm()
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new TaskCompletionSource();
        var email = new GatedEmailService(gate.Task);
        var queue = Queue();
        var dispatcher = new MailDispatcher(queue, email, NullLogger<MailDispatcher>.Instance);
        await dispatcher.StartAsync(ct);

        using (TenantContext.Enter("acme")) queue.Enqueue("a@x.test", EmailTemplate.EmailOtp, []);
        using (TenantContext.Enter("globex")) queue.Enqueue("b@x.test", EmailTemplate.EmailOtp, []);
        Assert.Equal(2, queue.Pending);
        Assert.Empty(email.Sent);

        gate.SetResult();
        await dispatcher.StopAsync(ct); // empties the queue first
        Assert.Equal(0, queue.Pending);
        Assert.Equal([("a@x.test", "acme"), ("b@x.test", "globex")], email.Sent.OrderBy(m => m.To));
    }

    [Fact]
    public async Task A_failed_delivery_does_not_stop_the_dispatcher()
    {
        var ct = TestContext.Current.CancellationToken;
        var email = new GatedEmailService(Task.CompletedTask, failFor: "bad@x.test");
        var queue = Queue();
        var dispatcher = new MailDispatcher(queue, email, NullLogger<MailDispatcher>.Instance);
        await dispatcher.StartAsync(ct);

        queue.Enqueue("bad@x.test", EmailTemplate.EmailOtp, []);
        queue.Enqueue("good@x.test", EmailTemplate.EmailOtp, []);
        await dispatcher.StopAsync(ct);

        Assert.Equal("good@x.test", Assert.Single(email.Sent).To);
        Assert.Equal(0, queue.Pending);
    }

    [Fact]
    public async Task A_hanging_mail_server_does_not_block_shutdown_past_the_host_deadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var queue = Queue();
        var dispatcher = new MailDispatcher(queue, new GatedEmailService(new TaskCompletionSource().Task), NullLogger<MailDispatcher>.Instance);
        await dispatcher.StartAsync(ct);
        queue.Enqueue("a@x.test", EmailTemplate.EmailOtp, []);

        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await dispatcher.StopAsync(deadline.Token).WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public void A_full_queue_drops_instead_of_blocking_the_request()
    {
        var queue = Queue();
        for (var i = 0; i < MailDispatchQueue.Capacity + 5; i++)
            queue.Enqueue($"u{i}@x.test", EmailTemplate.EmailOtp, []);
        Assert.Equal(MailDispatchQueue.Capacity, queue.Pending);
    }
}
