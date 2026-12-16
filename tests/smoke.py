"""Exercise the API on a fresh, disposable Compose project."""
import base64
import concurrent.futures
import json
import os
import urllib.error
import urllib.request
from datetime import date, timedelta

base = os.environ.get("TEST_API_URL", "http://127.0.0.1:18080") + "/api/v1/"
key = os.environ["BOT_API_KEY"]
admin = int(os.environ.get("BOOTSTRAP_ADMIN_TELEGRAM_ID", 90001))
s1, s2, tech1, tech2 = 90002, 90003, 90004, 90005

def call(user, path, body=None, expected=200, token=key):
    data = None if body is None else json.dumps(body).encode()
    request = urllib.request.Request(base + path, data=data, headers={
        "Content-Type": "application/json", "X-Bot-Key": token, "X-Telegram-Id": str(user)
    })
    try:
        with urllib.request.urlopen(request, timeout=15) as result:
            status = result.status
            payload = result.read()
            kind = result.headers.get_content_type()
    except urllib.error.HTTPError as error:
        status = error.code
        payload = error.read()
        kind = error.headers.get_content_type()
    assert status == expected, (path, status, expected, payload)
    return json.loads(payload) if kind == "application/json" else payload

call(admin, "organizations", expected=401, token="invalid")
orgs = call(admin, "organizations")
assert len(orgs) >= 2
org, foreign = [row["id"] for row in orgs[:2]]
users = {}
for tg in (s1, s2, tech1, tech2):
    users[tg] = call(tg, "users/register", {"organizationId": org})["id"]
for tech in (tech1, tech2):
    call(admin, "roles/grant", {"id": users[tech], "kind": "RepairStaff"})
    assert set(call(tech, "profile")[0]["roles"]) == {"Student", "RepairStaff"}

laptop = call(admin, "laptops/create", {
    "organizationId": foreign, "name": "Demo laptop", "inventory": "MST-1", "serial": "MST-S1",
    "description": "Demo", "processor": "Core i5", "ram": 16, "storage": 512, "gpu": False
})["id"]
assert call(s1, "catalog")[0]["id"] == laptop
today = date.today()
end = (today + timedelta(days=30)).isoformat()
period = call(admin, "periods/create", {
    "organizationId": org, "name": "Учебный семестр", "kind": "Semester",
    "start": (today - timedelta(days=2)).isoformat(), "end": end
})["id"]
rent = {"id": laptop, "periodId": period}
call(s1, "rentals/create", rent, 403)

image = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a0yQAAAAASUVORK5CYII="
for student in (s1, s2):
    doc = {"name": str(student), "photo": image}
    call(student, "students/submit", doc)
    call(student, f"students/{users[student]}/photo", expected=403)
    assert call(admin, f"students/{users[student]}/photo") == base64.b64decode(image)
    if student == s1:
        call(admin, "students/reject", {"id": users[student]})
        call(student, "students/submit", doc)
    call(admin, "students/verify", {"id": users[student]})

cancelled = call(s1, "rentals/create", rent)["id"]
call(s2, "rentals/cancel", {"id": cancelled}, 409)
call(s1, "rentals/cancel", {"id": cancelled})
assert call(s1, "catalog")[0]["status"] == "Available"
first = call(s1, "rentals/create", rent)["id"]
second = call(s2, "rentals/create", rent)["id"]
assert call(s1, "catalog")[0]["status"] == "Reserved"
call(s1, "rentals/create", rent, 409)
call(admin, "rentals/approve", {"id": second}, 409)
call(admin, "rentals/reject", {"id": second, "reason": "Проверка очередности"}, 409)
call(admin, "rentals/approve", {"id": first})
assert call(s2, "rentals")[0]["status"] == "Rejected"
call(s2, "rentals/create", rent, 409)
call(admin, "rentals/issue", {"id": first})
issued = call(s1, "rentals")[0]
assert issued["status"] == "Issued" and issued["expected_return_at"] == end
assert call(s1, "catalog") == []
call(admin, "rentals/return", {
    "id": first, "kind": "EquipmentFailure", "enabled": True, "description": "Замена батареи"
})
repair = call(tech1, "repairs")[0]["id"]

def try_accept(technician):
    try:
        call(technician, "repairs/accept", {"id": repair})
        return technician
    except AssertionError as error:
        assert error.args[0][1] == 409, error
        return None

with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
    winners = [tech for tech in pool.map(try_accept, [tech1, tech2]) if tech is not None]
assert len(winners) == 1
winner = winners[0]
loser = tech2 if winner == tech1 else tech1
call(loser, "repairs/complete", {"id": repair}, 409)
call(winner, "repairs/release", {"id": repair, "reason": "Передача заявки коллеге"})
call(loser, "repairs/accept", {"id": repair})
call(loser, "repairs/complete", {"id": repair})
assert call(s1, "catalog")[0]["status"] == "Available"
assert any(row["action"] == "release" for row in call(admin, "audit"))
print("Passed: auth, RBAC, photos, cross-organization catalog, FIFO, cancellation, issue, return, repair race, audit.")
