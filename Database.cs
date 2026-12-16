using System.Data;
using System.Text.Json;
using Npgsql;

sealed record Actor(int Id, int OrganizationId, long TelegramId, string[] Roles)
{
    public bool Has(string role) => Roles.Contains(role);
}

sealed class Rule(string message, int status = 409) : Exception(message)
{
    public int Status { get; } = status;
}

sealed class Database(NpgsqlDataSource source)
{
    public async Task Initialize(IConfiguration config)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var db = new Query(connection, tx);
        await db.Run(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "schema.sql")));
        foreach (var organization in (config["Organizations"] ?? "Демонстрационный университет")
                     .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await db.Run("INSERT INTO organizations(name) VALUES(@name) ON CONFLICT DO NOTHING", ("name", organization));

        if (long.TryParse(config["BootstrapAdminTelegramId"], out var telegram) && telegram > 0 &&
            await db.Scalar("SELECT 1 FROM audit_log WHERE action='bootstrap' LIMIT 1") is null)
        {
            var id = (int)(await db.Scalar("""
                INSERT INTO users(telegram_id, organization_id)
                VALUES (@tg, (SELECT min(id) FROM organizations))
                ON CONFLICT (telegram_id) DO UPDATE SET telegram_id = excluded.telegram_id RETURNING id
                """, ("tg", telegram)))!;
            if (await db.Run("INSERT INTO user_roles VALUES (@id,'Administrator') ON CONFLICT DO NOTHING", ("id", id)) == 1)
                await db.Audit(id, "bootstrap", "User", id, new { role = "Administrator" });
        }
        await tx.CommitAsync();
    }

    public async Task<T> Read<T>(Func<Query, Task<T>> work)
    {
        await using var connection = await source.OpenConnectionAsync();
        return await work(new Query(connection, null));
    }

    public async Task<T> Write<T>(Func<Query, Task<T>> work)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result = await work(new Query(connection, tx));
        await tx.CommitAsync();
        return result;
    }
}

sealed class Query(NpgsqlConnection connection, NpgsqlTransaction? transaction)
{
    private NpgsqlCommand Command(string sql, (string Name, object? Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public async Task<int> Run(string sql, params (string, object?)[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> Scalar(string sql, params (string, object?)[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteScalarAsync();
    }

    public async Task<List<Dictionary<string, object?>>> Rows(string sql, params (string, object?)[] parameters)
    {
        await using var command = Command(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public async Task<Actor> User(long telegram, bool write = false)
    {
        if (write)
            await Scalar("SELECT id FROM users WHERE telegram_id=@tg FOR UPDATE", ("tg", telegram));
        var rows = await Rows("""
            SELECT u.id, u.organization_id, ARRAY(SELECT role FROM user_roles WHERE user_id = u.id) AS roles
            FROM users u WHERE u.telegram_id = @tg AND u.is_active
            """, ("tg", telegram));
        var row = rows.SingleOrDefault() ?? throw new Rule("Сначала зарегистрируйтесь через /register.", 403);
        return new Actor((int)row["id"]!, (int)row["organization_id"]!, telegram, (string[])row["roles"]!);
    }

    public Task<int> Audit(int actor, string action, string type, int entity, object? details = null) =>
        Run("""
            INSERT INTO audit_log(user_id, action, entity_type, entity_id, details)
            VALUES (@actor,@action,@type,@entity,@details::jsonb)
            """, ("actor", actor), ("action", action), ("type", type), ("entity", entity),
            ("details", JsonSerializer.Serialize(details ?? new { })));

    public Task<int> Notify(int user, string message) => Run("""
        INSERT INTO outbox(telegram_id,message) SELECT telegram_id,@message FROM users WHERE id=@user
        """, ("user", user), ("message", message));
}
