using System.Globalization;
using System.Text.Json;

sealed record Input(int Id, int OrganizationId, int PeriodId, string? Name, string? Kind, string? Reason,
    DateOnly Start, DateOnly End, string? Inventory, string? Serial, string? Description, string? Processor,
    int Ram, int Storage, bool Gpu, int? Vram, bool Enabled, string? Photo);

sealed class Platform(Database database, IConfiguration config)
{
    public string PhotoDirectory => config["Photos:Directory"] ?? Path.Combine(AppContext.BaseDirectory, "private-photos");
    public int PhotoLimit => config.GetValue("Photos:MaxBytes", 2_000_000);

    private static void Require(Actor actor, string role)
    {
        if (!actor.Has(role)) throw new Rule($"Требуется роль {role}.", 403);
    }

    private static string Required(string? value, int limit = 500)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Length > limit)
            throw new Rule($"Обязательное поле, максимум {limit} символов.", 400);
        return normalized;
    }

    public Task<int> Mutate(long telegram, string group, string action, Input x) => database.Write(async db =>
    {
        if (group == "users" && action == "register")
        {
            var id = await db.Scalar("""
                INSERT INTO users(telegram_id,username,organization_id) VALUES(@tg,@name,COALESCE(NULLIF(@org, 0), (SELECT min(id) FROM organizations)))
                ON CONFLICT (telegram_id) DO NOTHING RETURNING id
                """, ("tg", telegram), ("name", x.Name?.Trim() is { Length: > 0 and <= 100 } name ? name : null),
                ("org", x.OrganizationId));
            if (id is not int newId) throw new Rule("Пользователь уже зарегистрирован.");
            await db.Run("INSERT INTO user_roles VALUES(@id,'Student')", ("id", newId));
            await db.Audit(newId, "register", "User", newId);
            await db.Audit(newId, "grant", "User", newId, new { role = "Student" });
            return newId;
        }

        var actor = await db.User(telegram, write: true);
        Require(actor, (group, action) switch
        {
            ("students", "submit") or ("rentals", "create" or "cancel") => "Student",
            ("repairs", "accept" or "release" or "complete") => "RepairStaff",
            _ => "Administrator"
        });

        return group switch
        {
            "users" or "roles" or "organizations" => await ManageAccounts(db, actor, group, action, x),
            "students" => await Students(db, actor, action, x),
            "laptops" => await Laptops(db, actor, action, x),
            "periods" => await Periods(db, actor, action, x),
            "rentals" => await Rentals.Apply(db, actor, action, x),
            "repairs" => await Repairs(db, actor, action, x),
            _ => throw new Rule("Операция не найдена.", 404)
        };
    });

    private static async Task<int> ManageAccounts(Query db, Actor actor, string group, string action, Input x)
    {
        if ((group, action) == ("organizations", "create"))
        {
            var id = (int)(await db.Scalar("INSERT INTO organizations(name) VALUES(@name) RETURNING id",
                ("name", Required(x.Name, 150))))!;
            await db.Audit(actor.Id, action, "Organization", id);
            return id;
        }
        if (x.Id == actor.Id) throw new Rule("Изменения собственной учётной записи выполняет другой администратор.");
        if (await db.Scalar("SELECT id FROM users WHERE id=@id FOR UPDATE", ("id", x.Id)) is null)
            throw new Rule("Пользователь не найден.", 404);

        if ((group, action) == ("users", "active"))
        {
            await db.Run("UPDATE users SET is_active=@active WHERE id=@id", ("active", x.Enabled), ("id", x.Id));
            await db.Audit(actor.Id, action, "User", x.Id, new { active = x.Enabled });
            return x.Id;
        }
        if (group != "roles" || action is not ("grant" or "revoke"))
            throw new Rule("Операция не найдена.", 404);
        if (x.Kind is not ("Student" or "Administrator" or "RepairStaff"))
            throw new Rule("Неизвестная роль.", 400);

        var changed = await db.Run(action == "grant"
            ? "INSERT INTO user_roles VALUES (@id,@role) ON CONFLICT DO NOTHING"
            : "DELETE FROM user_roles WHERE user_id=@id AND role=@role", ("id", x.Id), ("role", x.Kind));
        if (changed > 0) await db.Audit(actor.Id, action, "User", x.Id, new { role = x.Kind });
        return x.Id;
    }

    private async Task<int> Students(Query db, Actor actor, string action, Input x)
    {
        if (action == "submit")
        {
            var number = Required(x.Name, 80);
            if (await db.Scalar("SELECT verification_status FROM student_profiles WHERE user_id=@id FOR UPDATE",
                    ("id", actor.Id)) is string previous && previous != "Rejected")
                throw new Rule("Документ уже рассматривается или подтверждён.");
            byte[] photo;
            try { photo = Convert.FromBase64String(x.Photo ?? ""); }
            catch (FormatException) { throw new Rule("Некорректное фото.", 400); }
            var jpeg = photo.AsSpan().StartsWith(new byte[] { 255, 216, 255 });
            var png = photo.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            var formats = (config["Photos:Formats"] ?? "jpeg,png").Split(',', StringSplitOptions.TrimEntries);
            if (photo.Length > PhotoLimit || !(jpeg && formats.Contains("jpeg") || png && formats.Contains("png")))
                throw new Rule("Размер или формат фото не поддерживается.", 400);
            Directory.CreateDirectory(PhotoDirectory);
            var file = Guid.NewGuid().ToString("N") + (jpeg ? ".jpg" : ".png");
            await File.WriteAllBytesAsync(Path.Combine(PhotoDirectory, file), photo);
            await db.Run("""
                INSERT INTO student_profiles VALUES(@id,@number,'Pending',@file)
                ON CONFLICT(user_id) DO UPDATE SET student_number=excluded.student_number,
                    verification_status='Pending', student_card_file_path=excluded.student_card_file_path
                """, ("id", actor.Id), ("number", number), ("file", file));
            await db.Audit(actor.Id, action, "StudentProfile", actor.Id);
            return actor.Id;
        }
        if (action is not ("verify" or "reject")) throw new Rule("Операция не найдена.", 404);
        var status = action == "verify" ? "Verified" : "Rejected";
        if (await db.Run("""
            UPDATE student_profiles SET verification_status=@status WHERE user_id=@id AND verification_status='Pending'
            """, ("id", x.Id), ("status", status)) != 1)
            throw new Rule("Заявка на проверку уже рассмотрена или отсутствует.");
        await db.Audit(actor.Id, action, "StudentProfile", x.Id);
        await db.Notify(x.Id, status == "Verified"
            ? "Студенческий билет подтверждён. Можно подать заявку через /rent."
            : "Студенческий билет отклонён. Отправьте исправленные данные.");
        return x.Id;
    }

    public Task<string> Photo(long telegram, int student) => database.Read(async db =>
    {
        Require(await db.User(telegram), "Administrator");
        var name = (string?)await db.Scalar("SELECT student_card_file_path FROM student_profiles WHERE user_id=@id",
            ("id", student)) ?? throw new Rule("Фото не найдено.", 404);
        var path = Path.Combine(PhotoDirectory, Path.GetFileName(name));
        return File.Exists(path) ? path : throw new Rule("Фото не найдено.", 404);
    });

    private static async Task<int> Laptops(Query db, Actor actor, string action, Input x)
    {
        var id = x.Id;
        if (action == "retire")
        {
            if (await db.Run("UPDATE laptops SET status='Retired' WHERE id=@id AND status='Available'", ("id", id)) != 1)
                throw new Rule("Списать можно только доступный ноутбук.");
        }
        else
        {
            if (action is not ("create" or "edit")) throw new Rule("Операция не найдена.", 404);
            if (x.Ram <= 0 || x.Storage <= 0 || x.Vram is <= 0 || (!x.Gpu && x.Vram is not null))
                throw new Rule("Проверьте объёмы памяти и параметры видеокарты.", 400);
            var sql = action == "create"
                ? """
                  INSERT INTO laptops(organization_id,name,inventory_id,serial_number,description,processor,ram_size,storage_size,has_gpu,vram_size)
                  VALUES(@org,@name,@inv,@serial,@description,@cpu,@ram,@storage,@gpu,@vram) RETURNING id
                  """
                : """
                  UPDATE laptops SET organization_id=@org,name=@name,inventory_id=@inv,serial_number=@serial,
                     description=@description,processor=@cpu,ram_size=@ram,storage_size=@storage,has_gpu=@gpu,vram_size=@vram
                  WHERE id=@id AND status IN ('Available','Reserved','Maintenance') RETURNING id
                  """;
            id = (int?)await db.Scalar(sql, ("id", x.Id), ("org", x.OrganizationId), ("name", Required(x.Name, 150)),
                ("inv", Required(x.Inventory, 80)), ("serial", Required(x.Serial, 100)),
                ("description", Required(x.Description, 500)), ("cpu", Required(x.Processor, 150)),
                ("ram", x.Ram), ("storage", x.Storage), ("gpu", x.Gpu), ("vram", x.Vram)) ??
                throw new Rule("Редактирование недоступно при текущем статусе.");
        }
        await db.Audit(actor.Id, action, "Laptop", id);
        return id;
    }

    private static async Task<int> Periods(Query db, Actor actor, string action, Input x)
    {
        if (action is not ("create" or "edit")) throw new Rule("Операция не найдена.", 404);
        if (x.Kind is not ("Semester" or "AcademicYear") || x.Start == default || x.End < x.Start)
            throw new Rule("Проверьте тип и даты учебного периода.", 400);
        if (action == "edit" && await db.Scalar("SELECT id FROM academic_periods WHERE id=@id FOR UPDATE", ("id", x.Id)) is null)
            throw new Rule("Учебный период не найден.", 404);
        var sql = action == "create"
            ? """
              INSERT INTO academic_periods(organization_id,name,period_type,start_date,end_date,created_by_user_id)
              VALUES(@org,@name,@kind,@start,@end,@actor) RETURNING id
              """
            : """
              UPDATE academic_periods SET name=@name,period_type=@kind,start_date=@start,end_date=@end,organization_id=@org
              WHERE id=@id AND NOT EXISTS (SELECT 1 FROM rental_requests WHERE academic_period_id=@id)
              RETURNING id
              """;
        var id = (int?)await db.Scalar(sql, ("id", x.Id), ("org", x.OrganizationId), ("name", Required(x.Name, 150)),
            ("kind", x.Kind), ("start", x.Start), ("end", x.End), ("actor", actor.Id)) ??
            throw new Rule("Период с заявками нельзя редактировать.");
        await db.Audit(actor.Id, action, "AcademicPeriod", id);
        return id;
    }

    private static async Task<int> Repairs(Query db, Actor actor, string action, Input x)
    {
        if (action == "create")
        {
            var state = await db.Scalar("SELECT status FROM laptops WHERE id=@id FOR UPDATE", ("id", x.Id));
            if (state is not ("Available" or "Maintenance")) throw new Rule("Ноутбук недоступен для ремонта.");
            return await OpenRepair(db, actor.Id, x.Id, Required(x.Description));
        }
        if (action is not ("accept" or "release" or "complete")) throw new Rule("Операция не найдена.", 404);
        var reason = action == "release" ? Required(x.Reason) : null;
        var sql = action switch
        {
            "accept" => "UPDATE repair_requests SET status='InProgress',assigned_to_user_id=@actor WHERE id=@id AND status='Pending' RETURNING laptop_id",
            "release" => "UPDATE repair_requests SET status='Pending',assigned_to_user_id=NULL WHERE id=@id AND status='InProgress' AND assigned_to_user_id=@actor RETURNING laptop_id",
            _ => "UPDATE repair_requests SET status='Completed',completed_at=now() WHERE id=@id AND status='InProgress' AND assigned_to_user_id=@actor RETURNING laptop_id"
        };
        var laptop = (int?)await db.Scalar(sql, ("id", x.Id), ("actor", actor.Id)) ??
            throw new Rule("Заявка недоступна для этой операции.");
        if (action == "complete") await db.Run("UPDATE laptops SET status='Available' WHERE id=@id", ("id", laptop));
        await db.Audit(actor.Id, action, "RepairRequest", x.Id, new { reason });
        return x.Id;
    }

    internal static async Task<int> OpenRepair(Query db, int actor, int laptop, string description)
    {
        var id = (int)(await db.Scalar("""
            INSERT INTO repair_requests(laptop_id,created_by_user_id,description) VALUES(@laptop,@actor,@description)
            RETURNING id
            """, ("laptop", laptop), ("actor", actor), ("description", description)))!;
        await db.Run("UPDATE laptops SET status='Maintenance' WHERE id=@laptop", ("laptop", laptop));
        await db.Audit(actor, "create", "RepairRequest", id);
        return id;
    }

    public Task<List<Dictionary<string, object?>>> List(long telegram, string group, int page) => database.Read(async db =>
    {
        Actor? actor = group == "organizations" ? null : await db.User(telegram);
        bool admin = actor?.Has("Administrator") == true;
        string sql;
        switch (group)
        {
            case "organizations":
                sql = "SELECT id,name FROM organizations ORDER BY id"; break;
            case "profile":
                sql = """
                    SELECT u.id,u.organization_id,o.name AS university,
                        ARRAY(SELECT role FROM user_roles WHERE user_id=u.id) AS roles,p.verification_status
                    FROM users u JOIN organizations o ON o.id=u.organization_id
                    LEFT JOIN student_profiles p ON p.user_id=u.id WHERE u.id=@actor
                    """; break;
            case "catalog":
                if (!admin) Require(actor!, "Student");
                sql = """
                    SELECT l.id,l.name,o.name AS organization,l.status,l.description,l.processor,l.ram_size,l.storage_size,l.has_gpu,l.vram_size,
                        NOT EXISTS(SELECT 1 FROM rental_requests WHERE laptop_id=l.id AND status='Approved') AS accepts_requests,
                        @student AS is_student
                    FROM laptops l JOIN organizations o ON o.id=l.organization_id
                    WHERE l.status IN ('Available','Reserved') ORDER BY l.id
                    """; break;
            case "rental-periods":
            case "periods":
                if (!admin || group == "rental-periods") Require(actor!, "Student");
                sql = """
                    SELECT id,organization_id,name,period_type,start_date,end_date FROM academic_periods
                    WHERE @admin OR (organization_id=@org AND (now() AT TIME ZONE 'Europe/Moscow')::date BETWEEN start_date AND end_date)
                    ORDER BY end_date,id
                    """; break;
            case "rentals":
                if (!admin) Require(actor!, "Student");
                sql = """
                    SELECT r.id,r.laptop_id,l.name,r.student_id,r.academic_period_id,r.status,r.rejection_reason,
                        r.expected_return_at,r.return_reason,r.created_at
                    FROM rental_requests r JOIN laptops l ON l.id=r.laptop_id
                    WHERE @admin OR r.student_id=@actor ORDER BY
                        CASE r.status WHEN 'Pending' THEN 0 WHEN 'Approved' THEN 1 WHEN 'Issued' THEN 2 ELSE 3 END, r.created_at,r.id
                    """; break;
            case "repairs":
                Require(actor!, "RepairStaff");
                sql = """
                    SELECT r.id,r.laptop_id,l.name,r.description,r.status FROM repair_requests r JOIN laptops l ON l.id=r.laptop_id
                    WHERE r.status='Pending' OR r.assigned_to_user_id=@actor ORDER BY r.created_at,r.id
                    """; break;
            case "laptops":
                Require(actor!, "Administrator");
                sql = "SELECT * FROM laptops ORDER BY id"; break;
            case "users":
                Require(actor!, "Administrator");
                sql = """
                    SELECT u.id,u.telegram_id,u.username,u.organization_id,u.is_active,
                        ARRAY(SELECT role FROM user_roles WHERE user_id=u.id) AS roles FROM users u ORDER BY u.id
                    """; break;
            case "students":
                Require(actor!, "Administrator");
                sql = """
                    SELECT p.user_id,p.student_number,p.verification_status,u.organization_id
                    FROM student_profiles p JOIN users u ON u.id=p.user_id WHERE p.verification_status='Pending' ORDER BY p.user_id
                    """; break;
            case "audit":
                Require(actor!, "Administrator");
                sql = "SELECT * FROM audit_log ORDER BY id DESC"; break;
            default:
                throw new Rule("Раздел не найден.", 404);
        }
        return await db.Rows(sql + " LIMIT 5 OFFSET @offset", ("actor", actor?.Id ?? 0),
            ("org", actor?.OrganizationId ?? 0), ("admin", admin && group != "rental-periods"),
            ("student", actor?.Has("Student") == true), ("offset", (page - 1) * 5));
    });
}
