using System.Net;
using System.Text.Json;
using RabbitMQ.Client;

sealed record Notification(long Id, long TelegramId, string Message);

abstract class RabbitWorker(IConfiguration config, ILogger logger) : BackgroundService
{
    protected const string Queue = "mystudylaptop.v1.notifications";
    protected virtual bool Enabled => true;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory
                {
                    Uri = new Uri(config["RabbitMq"] ?? "amqp://guest:guest@localhost:5672")
                };
                await using var connection = await factory.CreateConnectionAsync(ct);
                await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
                await channel.QueueDeclareAsync(Queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
                while (!ct.IsCancellationRequested)
                    if (!await Process(channel, ct)) await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Повтор обработки RabbitMQ после ошибки {Type}", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    protected abstract Task<bool> Process(IChannel channel, CancellationToken ct);
}

sealed class OutboxPublisher(Database db, IConfiguration config, ILogger<OutboxPublisher> logger)
    : RabbitWorker(config, logger)
{
    protected override Task<bool> Process(IChannel channel, CancellationToken ct) => db.Write(async query =>
    {
        var row = (await query.Rows("""
            SELECT id,telegram_id,message FROM outbox WHERE published_at IS NULL
            ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED
            """)).SingleOrDefault();
        if (row is null) return false;
        var data = new Notification((long)row["id"]!, (long)row["telegram_id"]!, (string)row["message"]!);
        await channel.BasicPublishAsync("", Queue, mandatory: true,
            new BasicProperties { Persistent = true, MessageId = data.Id.ToString() },
            JsonSerializer.SerializeToUtf8Bytes(data), ct);
        await query.Run("UPDATE outbox SET published_at=now() WHERE id=@id", ("id", data.Id));
        logger.LogInformation("Событие {EventId} поставлено в очередь уведомлений", data.Id);
        return true;
    });
}

sealed class Delivery(TelegramGateway telegram, IConfiguration config, ILogger<Delivery> logger)
    : RabbitWorker(config, logger)
{
    protected override bool Enabled => telegram.Configured;

    protected override async Task<bool> Process(IChannel channel, CancellationToken ct)
    {
        var delivery = await channel.BasicGetAsync(Queue, autoAck: false, ct);
        if (delivery is null) return false;
        var data = JsonSerializer.Deserialize<Notification>(delivery.Body.Span)
            ?? throw new InvalidDataException("Пустое уведомление.");
        try { await telegram.Send(data.TelegramId, data.Message, ct); }
        catch (TelegramFailure e) when (e.Status is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
        {
            logger.LogWarning("Telegram отклонил уведомление {EventId} с кодом {Status}", data.Id, (int)e.Status);
        }
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
        return true;
    }
}
