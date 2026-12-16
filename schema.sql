CREATE SCHEMA IF NOT EXISTS rental_v1;
SET search_path TO rental_v1;

CREATE TABLE IF NOT EXISTS organizations (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL UNIQUE
);
CREATE TABLE IF NOT EXISTS users (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    telegram_id bigint NOT NULL UNIQUE,
    username text,
    organization_id integer NOT NULL REFERENCES organizations,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    is_active boolean NOT NULL DEFAULT true
);
CREATE TABLE IF NOT EXISTS roles (name text PRIMARY KEY);
INSERT INTO roles VALUES ('Student'), ('Administrator'), ('RepairStaff') ON CONFLICT DO NOTHING;
CREATE TABLE IF NOT EXISTS user_roles (
    user_id integer REFERENCES users,
    role text REFERENCES roles,
    PRIMARY KEY (user_id, role)
);
CREATE TABLE IF NOT EXISTS student_profiles (
    user_id integer PRIMARY KEY REFERENCES users,
    student_number text NOT NULL,
    verification_status text NOT NULL CHECK (verification_status IN ('Pending','Verified','Rejected')),
    student_card_file_path text NOT NULL
);
CREATE TABLE IF NOT EXISTS laptops (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    organization_id integer NOT NULL REFERENCES organizations,
    name text NOT NULL,
    inventory_id text NOT NULL,
    serial_number text NOT NULL UNIQUE,
    description text NOT NULL,
    processor text NOT NULL,
    ram_size integer NOT NULL CHECK (ram_size > 0),
    storage_size integer NOT NULL CHECK (storage_size > 0),
    has_gpu boolean NOT NULL,
    vram_size integer CHECK (vram_size IS NULL OR (vram_size > 0 AND has_gpu)),
    status text NOT NULL DEFAULT 'Available'
        CHECK (status IN ('Available','Reserved','Rented','Maintenance','Retired')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    UNIQUE (organization_id, inventory_id)
);
CREATE TABLE IF NOT EXISTS academic_periods (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    organization_id integer NOT NULL REFERENCES organizations,
    name text NOT NULL,
    period_type text NOT NULL CHECK (period_type IN ('Semester','AcademicYear')),
    start_date date NOT NULL,
    end_date date NOT NULL CHECK (end_date >= start_date),
    created_by_user_id integer NOT NULL REFERENCES users,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE IF NOT EXISTS rental_requests (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    laptop_id integer NOT NULL REFERENCES laptops,
    student_id integer NOT NULL REFERENCES users,
    academic_period_id integer NOT NULL REFERENCES academic_periods,
    status text NOT NULL DEFAULT 'Pending'
        CHECK (status IN ('Pending','Approved','Rejected','Cancelled','Issued','Returned')),
    rejection_reason text CHECK (status <> 'Rejected' OR length(trim(rejection_reason)) > 0),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    reviewed_at timestamptz,
    reviewed_by_user_id integer REFERENCES users,
    issued_at timestamptz,
    issued_by_user_id integer REFERENCES users,
    expected_return_at date,
    returned_at timestamptz,
    returned_by_user_id integer REFERENCES users,
    return_reason text CHECK (return_reason IN ('PeriodExpired','EquipmentFailure','NoLongerNeeded')),
    CHECK (status <> 'Rejected' OR rejection_reason IS NOT NULL)
);
CREATE UNIQUE INDEX IF NOT EXISTS one_active_per_student ON rental_requests (student_id)
    WHERE status IN ('Pending','Approved','Issued');
CREATE UNIQUE INDEX IF NOT EXISTS one_allocation_per_laptop ON rental_requests (laptop_id)
    WHERE status IN ('Approved','Issued');
CREATE INDEX IF NOT EXISTS rental_queue ON rental_requests (laptop_id, created_at, id) WHERE status = 'Pending';
CREATE TABLE IF NOT EXISTS repair_requests (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    laptop_id integer NOT NULL REFERENCES laptops,
    created_by_user_id integer NOT NULL REFERENCES users,
    assigned_to_user_id integer REFERENCES users,
    description text NOT NULL,
    status text NOT NULL DEFAULT 'Pending' CHECK (status IN ('Pending','InProgress','Completed')),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    completed_at timestamptz
);
CREATE UNIQUE INDEX IF NOT EXISTS one_open_repair ON repair_requests (laptop_id) WHERE status <> 'Completed';
CREATE TABLE IF NOT EXISTS audit_log (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id integer NOT NULL REFERENCES users,
    action text NOT NULL,
    entity_type text NOT NULL,
    entity_id integer NOT NULL,
    details jsonb NOT NULL DEFAULT '{}',
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE TABLE IF NOT EXISTS outbox (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    telegram_id bigint NOT NULL,
    message text NOT NULL,
    published_at timestamptz
);
CREATE OR REPLACE FUNCTION prevent_audit_changes() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Audit log is append-only';
END;
$$;
CREATE OR REPLACE TRIGGER audit_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON audit_log
    FOR EACH STATEMENT EXECUTE FUNCTION prevent_audit_changes();
