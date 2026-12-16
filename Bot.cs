using System.Globalization;
using System.Text.Json;

sealed class Bot(TelegramGateway telegram, IConfiguration config, ILogger<Bot> logger) : BackgroundService
{
    private readonly HttpClient backend = new()
    {
        BaseAddress = new Uri(config["BackendUrl"] ?? "http://localhost:8080/"),
        Timeout = TimeSpan.FromSeconds(15)
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!telegram.Configured)
        {
            logger.LogWarning("Для запуска Telegram-бота настройте Telegram__Token.");
            return;
        }

        long offset = 0;
        var connected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await telegram.Call("getUpdates", new { offset, timeout = 25, allowed_updates = new[] { "message" } }, ct);
                if (!connected)
                {
                    logger.LogInformation("Соединение с Telegram Bot API установлено.");
                    connected = true;
                }
                foreach (var update in updates.EnumerateArray())
                {
                    if (update.TryGetProperty("message", out var message) &&
                        message.GetProperty("chat").GetProperty("type").GetString() == "private")
                    {
                        var sender = message.GetProperty("from");
                        var id = sender.GetProperty("id").GetInt64();
                        var username = sender.TryGetProperty("username", out var handle) ? handle.GetString() : null;
                        try { await Handle(id, username, message, ct); }
                        catch (Rule e) { await telegram.Send(id, e.Message, ct); }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("Ошибка обработки команды Telegram {Type}", e.GetType().Name);
                            await telegram.Send(id, "Команда временно недоступна.", ct);
                        }
                    }
                    offset = update.GetProperty("update_id").GetInt64() + 1;
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Ошибка получения обновлений Telegram {Type}", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private async Task Handle(long id, string? username, JsonElement message, CancellationToken ct)
    {
        if (message.TryGetProperty("photo", out var photos))
        {
            var number = message.TryGetProperty("caption", out var caption) ? caption.GetString() : null;
            if (string.IsNullOrWhiteSpace(number)) throw new Rule("Добавьте номер студбилета в подпись к фото.");
            var fileId = photos.EnumerateArray().Last().GetProperty("file_id").GetString()!;
            var photo = Convert.ToBase64String(await telegram.Download(fileId, ct));
            await Post(id, "students/submit", new { name = number, photo }, ct);
            return;
        }
        if (!message.TryGetProperty("text", out var text)) return;
        var parts = text.GetString()!.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var command = parts[0].Split('@')[0];
        var args = (parts.Length > 1 ? parts[1] : "").Split('|', StringSplitOptions.TrimEntries);
        string Arg(int i) => i < args.Length && args[i].Length > 0 ? args[i] : throw new Rule("Проверьте параметры команды. См. /help.");
        int Num(int i) => int.TryParse(Arg(i), out var result) && result > 0 ? result : throw new Rule("Укажите положительный числовой ID или объём.");
        DateOnly Date(int i) => DateOnly.TryParseExact(Arg(i), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new Rule("Формат даты ГГГГ-ММ-ДД.");
        bool Flag(int i) => Arg(i) switch { "yes" => true, "no" => false, _ => throw new Rule("Укажите yes или no.") };
        if (command is "/start" or "/help")
        {
            await telegram.Send(id, command == "/start" ? $"{Help}\n\nВаш Telegram ID: {id}" : Help, ct);
            return;
        }
        var group = command.TrimStart('/');
        if (group is "organizations" or "profile" or "catalog" or "periods" or "rentals" or "repairs" or "laptops" or "users" or "students" or "audit")
        {
            await List(id, group, parts.Length == 2 ? Num(0) : 1, ct);
            return;
        }
        if (command == "/photo")
        {
            using var response = await Request(id, $"students/{Num(0)}/photo", null, ct);
            await telegram.SendPhoto(id, await response.Content.ReadAsByteArrayAsync(ct),
                response.Content.Headers.ContentType?.MediaType ?? "image/jpeg", ct);
            return;
        }

        (string Route, object Data) request = command switch
        {
            "/register" => ("users/register", new { organizationId = Num(0), name = username }),
            "/org_add" => ("organizations/create", new { name = Arg(0) }),
            "/user_active" => ("users/active", new { id = Num(0), enabled = Flag(1) }),
            "/grant" or "/revoke_role" => ("roles/" + (command == "/grant" ? "grant" : "revoke"), new { id = Num(0), kind = Arg(1) }),
            "/verify" or "/reject_student" => ("students/" + (command == "/verify" ? "verify" : "reject"), new { id = Num(0) }),
            "/laptop_add" or "/laptop_edit" => Laptop(),
            "/retire" => ("laptops/retire", new { id = Num(0) }),
            "/period_add" or "/period_edit" => Period(),
            "/rent" => ("rentals/create", new { id = Num(0), periodId = Num(1) }),
            "/cancel" or "/approve" or "/issue" => ("rentals/" + group, new { id = Num(0) }),
            "/reject" or "/revoke" => ("rentals/" + group, new { id = Num(0), reason = Arg(1) }),
            "/return" => ("rentals/return", new { id = Num(0), kind = Arg(1), enabled = Flag(2),
                description = args.Length > 3 ? args[3] : null }),
            "/repair_add" => ("repairs/create", new { id = Num(0), description = Arg(1) }),
            "/accept" or "/complete" => ("repairs/" + group, new { id = Num(0) }),
            "/release" => ("repairs/release", new { id = Num(0), reason = Arg(1) }),
            _ => throw new Rule("Неизвестная команда. См. /help.")
        };
        await Post(id, request.Route, request.Data, ct);

        (string, object) Laptop()
        {
            var edit = command == "/laptop_edit";
            var i = edit ? 1 : 0;
            return ("laptops/" + (edit ? "edit" : "create"), new { id = edit ? Num(0) : 0,
                organizationId = Num(i), name = Arg(i + 1), inventory = Arg(i + 2), serial = Arg(i + 3),
                description = Arg(i + 4), processor = Arg(i + 5), ram = Num(i + 6), storage = Num(i + 7),
                gpu = Flag(i + 8), vram = args.Length > i + 9 && args[i + 9] != "-" ? Num(i + 9) : (int?)null });
        }

        (string, object) Period()
        {
            var edit = command == "/period_edit";
            var i = edit ? 1 : 0;
            return ("periods/" + (edit ? "edit" : "create"), new { id = edit ? Num(0) : 0,
                organizationId = Num(i), name = Arg(i + 1), kind = Arg(i + 2), start = Date(i + 3), end = Date(i + 4) });
        }
    }

    private async Task<HttpResponseMessage> Request(long user, string path, object? data, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(data is null ? HttpMethod.Get : HttpMethod.Post, "api/v1/" + path);
        request.Headers.Add("X-Bot-Key", config["BotApiKey"]);
        request.Headers.Add("X-Telegram-Id", user.ToString(CultureInfo.InvariantCulture));
        if (data is not null) request.Content = JsonContent.Create(data);
        var response = await backend.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var error = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            throw new Rule(error.GetProperty("error").GetString() ?? "Ошибка API.");
        }
    }

    private async Task Post(long id, string path, object data, CancellationToken ct)
    {
        using var response = await Request(id, path, data, ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        await telegram.Send(id, $"Готово. Запись №{result.GetProperty("id").GetInt32()}.", ct);
    }

    private async Task List(long id, string group, int page, CancellationToken ct)
    {
        using var response = await Request(id, $"{group}?page={page}", null, ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        var blocks = result.EnumerateArray().Select(row => string.Join("\n", row.EnumerateObject()
            .Where(item => item.Value.ValueKind != JsonValueKind.Null)
            .Select(item => $"{Labels.GetValueOrDefault(item.Name, item.Name)} · {item.Value}"))).ToArray();
        if (blocks.Length == 0) { await telegram.Send(id, "На этой странице записей нет.", ct); return; }
        foreach (var block in blocks)
            await telegram.Send(id, block.Length > 3900 ? block[..3900] : block, ct);
        if (blocks.Length == 5) await telegram.Send(id, $"Следующая страница — /{group} {page + 1}", ct);
    }

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["id"]="ID", ["name"]="Название", ["organization"]="Организация", ["organization_id"]="ID организации",
        ["laptop_id"]="ID ноутбука", ["student_id"]="ID студента", ["user_id"]="ID пользователя",
        ["status"]="Статус", ["verification_status"]="Верификация", ["description"]="Описание",
        ["student_number"]="Студбилет", ["expected_return_at"]="Вернуть до", ["rejection_reason"]="Причина отказа",
        ["start_date"]="Начало", ["end_date"]="Окончание", ["period_type"]="Тип периода",
        ["processor"]="Процессор", ["ram_size"]="ОЗУ, ГБ", ["storage_size"]="Накопитель, ГБ",
        ["has_gpu"]="Видеокарта", ["vram_size"]="Видеопамять, ГБ", ["accepts_requests"]="Приём заявок",
        ["roles"]="Роли", ["created_at"]="Создано", ["return_reason"]="Причина возврата"
    };

    private const string Help = """
        MyStudyLaptop · аренда ноутбуков

        /organizations — список организаций
        /register ID_организации — регистрация
        /profile — мой профиль и роли
        Студент отправляет фото студбилета с его номером в подписи в этот чат.

        Студент
        /catalog · /periods · /rentals
        /rent ID_ноутбука|ID_периода
        /cancel ID_заявки

        Администратор
        /users · /students · /laptops · /rentals · /audit
        /photo ID_пользователя
        /verify ID · /reject_student ID
        /org_add название
        /grant ID|роль · /revoke_role ID|роль
        Роли: Student, Administrator, RepairStaff
        /user_active ID|yes или no
        /laptop_add ID_организации|название|инвентарный|серийный|описание|процессор|ОЗУ|накопитель|GPU yes/no|VRAM или -
        /laptop_edit ID_ноутбука|те же поля
        /retire ID_ноутбука
        /period_add ID_организации|название|Semester или AcademicYear|начало ГГГГ-ММ-ДД|конец ГГГГ-ММ-ДД
        /period_edit ID_периода|те же поля
        /approve ID · /reject ID|причина · /revoke ID|причина · /issue ID
        /return ID|PeriodExpired, EquipmentFailure или NoLongerNeeded|ремонт yes/no|описание ремонта при yes
        /repair_add ID_ноутбука|описание

        Ремонтная служба
        /repairs · /accept ID · /complete ID
        /release ID|причина

        Для списков можно указать номер страницы через пробел, например /catalog 2.
        """;
}
