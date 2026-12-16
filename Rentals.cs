sealed class Rentals
{
    private const string Today = "(now() AT TIME ZONE 'Europe/Moscow')::date";

    public static async Task<int> Apply(Query db, Actor actor, string action, Input x)
    {
        if (action == "create") return await Create(db, actor, x);
        if (action is not ("approve" or "reject" or "cancel" or "issue" or "return" or "revoke"))
            throw new Rule("Операция не найдена.", 404);

        if (await db.Scalar("SELECT laptop_id FROM rental_requests WHERE id=@id", ("id", x.Id)) is not int laptop)
            throw new Rule("Заявка не найдена.", 404);
        await LockLaptop(db, laptop);

        var request = (await db.Rows("""
            SELECT status,student_id,academic_period_id FROM rental_requests WHERE id=@id
            """, ("id", x.Id))).Single();
        var student = (int)request["student_id"]!;
        var status = (string)request["status"]!;
        var expected = action switch { "issue" or "revoke" => "Approved", "return" => "Issued", _ => "Pending" };
        if (status != expected || (action == "cancel" && student != actor.Id))
            throw new Rule("Заявка недоступна для этой операции.");
        if (action is "approve" or "reject")
        {
            var head = await db.Scalar("""
                SELECT id FROM rental_requests WHERE laptop_id=@laptop AND status='Pending' ORDER BY created_at,id LIMIT 1
                """, ("laptop", laptop));
            if (!Equals(head, x.Id)) throw new Rule("Сначала рассмотрите предыдущую заявку на этот ноутбук.");
        }

        string? reason = null;
        switch (action)
        {
            case "approve":
                await Review(db, actor.Id, x.Id, "Approved", null);
                var rejected = await db.Rows("""
                    UPDATE rental_requests SET status='Rejected',rejection_reason='Ноутбук выделен другому студенту.',
                      reviewed_at=now(),reviewed_by_user_id=@actor WHERE laptop_id=@laptop AND status='Pending'
                    RETURNING id,student_id
                    """, ("actor", actor.Id), ("laptop", laptop));
                foreach (var other in rejected)
                {
                    var otherId = (int)other["id"]!;
                    await db.Audit(actor.Id, "auto_reject", "RentalRequest", otherId, new { approved = x.Id });
                    await db.Notify((int)other["student_id"]!, $"Заявка №{otherId} отклонена. Ноутбук выделен другому студенту.");
                }
                break;
            case "reject":
            case "revoke":
                reason = x.Reason?.Trim();
                if (string.IsNullOrEmpty(reason) || reason.Length > 500) throw new Rule("Укажите причину отказа.", 400);
                await Review(db, actor.Id, x.Id, "Rejected", reason);
                await ReleaseLaptop(db, laptop);
                break;
            case "cancel":
                await db.Run("UPDATE rental_requests SET status='Cancelled' WHERE id=@id", ("id", x.Id));
                await ReleaseLaptop(db, laptop);
                break;
            case "issue":
                var end = await db.Scalar($"SELECT end_date FROM academic_periods WHERE id=@period AND end_date >= {Today}",
                    ("period", request["academic_period_id"]));
                if (end is null) throw new Rule("Выбранный учебный период уже закончился.");
                await db.Run("""
                    UPDATE rental_requests SET status='Issued',issued_at=now(),issued_by_user_id=@actor,
                        expected_return_at=@end::date WHERE id=@id
                    """, ("actor", actor.Id), ("end", end), ("id", x.Id));
                await db.Run("UPDATE laptops SET status='Rented' WHERE id=@id", ("id", laptop));
                break;
            case "return":
                if (x.Kind is not ("PeriodExpired" or "EquipmentFailure" or "NoLongerNeeded"))
                    throw new Rule("Укажите допустимую причину возврата.", 400);
                if (x.Enabled && (string.IsNullOrWhiteSpace(x.Description) || x.Description.Trim().Length > 500))
                    throw new Rule("Опишите неисправность для ремонтной заявки.", 400);
                reason = x.Kind;
                await db.Run("""
                    UPDATE rental_requests SET status='Returned',returned_at=now(),returned_by_user_id=@actor,
                        return_reason=@reason WHERE id=@id
                    """, ("actor", actor.Id), ("reason", reason), ("id", x.Id));
                if (x.Enabled) await Platform.OpenRepair(db, actor.Id, laptop, x.Description!.Trim());
                else await db.Run("UPDATE laptops SET status='Available' WHERE id=@id", ("id", laptop));
                break;
        }

        await db.Audit(actor.Id, action, "RentalRequest", x.Id, new { reason, maintenance = action == "return" && x.Enabled });
        var message = action switch
        {
            "approve" => $"Заявка №{x.Id} одобрена. Свяжитесь с администратором для получения ноутбука.",
            "reject" or "revoke" => $"Заявка №{x.Id} отклонена. Причина — {reason}",
            "issue" => $"Ноутбук по заявке №{x.Id} выдан. Дата возврата доступна через /rentals.",
            "return" => $"Возврат по заявке №{x.Id} зарегистрирован.",
            _ => null
        };
        if (message is not null) await db.Notify(student, message);
        return x.Id;
    }

    private static async Task<int> Create(Query db, Actor actor, Input x)
    {
        if (!Equals("Verified", await db.Scalar(
                "SELECT verification_status FROM student_profiles WHERE user_id=@id FOR SHARE", ("id", actor.Id))))
            throw new Rule("Для аренды требуется подтверждённый студенческий билет.", 403);
        var status = await LockLaptop(db, x.Id);
        if (status is not ("Available" or "Reserved") ||
            await db.Scalar("SELECT 1 FROM rental_requests WHERE laptop_id=@id AND status='Approved'", ("id", x.Id)) is not null)
            throw new Rule("Ноутбук сейчас не принимает заявки.");
        if (await db.Scalar($"""
            SELECT id FROM academic_periods WHERE id=@id AND organization_id=@org
                AND {Today} BETWEEN start_date AND end_date FOR SHARE
            """, ("id", x.PeriodId), ("org", actor.OrganizationId)) is null)
            throw new Rule("Выберите действующий учебный период своей организации.", 400);
        if (await db.Scalar("""
            SELECT 1 FROM rental_requests WHERE student_id=@id AND status IN ('Pending','Approved','Issued')
            """, ("id", actor.Id)) is not null)
            throw new Rule("У вас уже есть активная заявка.");
        var id = (int)(await db.Scalar("""
            INSERT INTO rental_requests(laptop_id,student_id,academic_period_id)
            VALUES(@laptop,@student,@period) RETURNING id
            """, ("laptop", x.Id), ("student", actor.Id), ("period", x.PeriodId)))!;
        await db.Run("UPDATE laptops SET status='Reserved' WHERE id=@id", ("id", x.Id));
        await db.Audit(actor.Id, "create", "RentalRequest", id);
        return id;
    }

    private static Task<object?> LockLaptop(Query db, int laptop) =>
        db.Scalar("SELECT status FROM laptops WHERE id=@id FOR UPDATE", ("id", laptop));

    private static Task<int> Review(Query db, int actor, int id, string status, string? reason) => db.Run("""
        UPDATE rental_requests SET status=@status,rejection_reason=@reason,reviewed_by_user_id=@actor,
            reviewed_at=now() WHERE id=@id
        """, ("actor", actor), ("id", id), ("status", status), ("reason", reason));

    private static Task<int> ReleaseLaptop(Query db, int laptop) => db.Run("""
        UPDATE laptops SET status='Available' WHERE id=@id AND status='Reserved' AND NOT EXISTS (
            SELECT 1 FROM rental_requests WHERE laptop_id=@id AND status IN ('Pending','Approved','Issued')
        )
        """, ("id", laptop));
}
