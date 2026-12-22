"""Prepare and rehearse a same-schema MailServer GUID upgrade on a local MySQL copy."""

import argparse
import hashlib
import json
import os
import re
import uuid
from collections import defaultdict
from pathlib import Path

import pymysql
from pymysql.cursors import DictCursor


GUID = re.compile(r"(?i)\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b")
HISTORY = "__efmigrationshistory"
ARCHIVE_ONLY = {"audit_records", "delivery_attempts", "task_executions"}
RESET = {"configuration_process_statuses", "task_leases"}
DERIVED = {
    "bounce_notifications", "domain_delivery_probes", "message_fetch_metadata",
    "message_search_records", "stored_message_recipients",
}


def identifier(name):
    if len(name) > 64 or not re.fullmatch(r"[a-zA-Z0-9_-]+", name):
        raise ValueError("Unsupported MySQL identifier")
    return "\x60" + name + "\x60"


def read_tables(cursor, schema):
    cursor.execute(
        "SELECT TABLE_NAME, ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA=%s",
        (schema,),
    )
    tables = set()
    for row in cursor.fetchall():
        if row["ENGINE"] != "InnoDB":
            raise ValueError("Upgrade requires InnoDB base tables")
        tables.add(row["TABLE_NAME"].lower())
    return tables


def rows(cursor, schema, table):
    cursor.execute(f"SELECT * FROM {identifier(schema)}.{identifier(table)}")
    return cursor.fetchall()


def target_order(path):
    sql = path.read_text(encoding="utf-8-sig")
    return [name.lower() for name in re.findall(r"^CREATE TABLE (?:IF NOT EXISTS )?\x60(\w+)\x60", sql, re.M)]


def snowflake_id(index):
    return ((1 + index // 4096) << 22) | (1023 << 12) | (index % 4096)


def build_ids(source, columns):
    ids = set()
    for table, data in source.items():
        for row in data:
            for col in columns[table]:
                value = row[col]
                if value is not None:
                    ids.add(uuid.UUID(value))
            for key in ("IdempotencyKey", "ResourceKey"):
                for value in GUID.findall(row.get(key) or ""):
                    ids.add(uuid.UUID(value))
    # Reserve historic timestamp bits, before this installation, for imported IDs.
    # Worker 1023 and the sequence bits retain the application's Snowflake layout.
    return {value: snowflake_id(i) for i, value in enumerate(sorted(ids))}


def verified_files(messages, root):
    count = 0
    for row in messages:
        key = row["ContentKey"]
        if not re.fullmatch(r"[0-9a-f]{64}", key):
            raise ValueError("Unexpected message content key")
        path = root / key[:2] / key[2:4] / (key + ".eml")
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        if digest != key or path.stat().st_size != row["Size"]:
            raise ValueError("Message file hash or size mismatch")
        count += 1
    return count


def require_quiescent(source):
    checks = [
        ("delivery_jobs", {"Processing"}),
        ("cleanup_queue", {"Processing"}),
        ("scheduled_tasks", {"Running"}),
        ("mailbox_folder_deletion_jobs", {"Running"}),
    ]
    for table, states in checks:
        if any(row["Status"] in states for row in source[table]):
            raise ValueError(f"Resolve running work in {table} before importing")
    if any(row["DeletedAt"] is not None for row in source["mailbox_messages"]):
        raise ValueError("Determine QuotaReleased from the old ledger for deleted messages")
    if any(row["CompletedAt"] is None and row["LeaseOwner"]
           for row in source["tls_report_deliveries"]):
        raise ValueError("Resolve leased TLS report deliveries before importing")


def translate(source, guid_columns, ids, target_columns):
    result = defaultdict(list)
    accounts = {row["Id"]: row for row in source["mail_accounts"]}
    domains = {row["Id"]: row["Name"] for row in source["mail_domains"]}
    mailbox_rows = defaultdict(list)
    for row in source["mailbox_messages"]:
        mailbox_rows[row["MailboxId"]].append(row)
    quarantine = defaultdict(set)
    for row in source["quarantine_records"]:
        quarantine[row["MessageId"]].update(parse_addresses(row["RecipientsJson"]))
    next_recipient = len(ids)
    for table, data in source.items():
        if table == HISTORY or table in ARCHIVE_ONLY | RESET:
            continue
        for old in data:
            row = {}
            for col, value in old.items():
                if col not in target_columns[table]:
                    if table == "stored_messages" and col in {
                        "WebmailRecipientsJson", "WebmailSubmissionAccountId"
                    }:
                        continue
                    raise ValueError(f"Unmapped source column {table}.{col}")
                if value is not None and col in guid_columns[table]:
                    value = ids[uuid.UUID(value)]
                if value and col in {"IdempotencyKey", "ResourceKey"}:
                    value = GUID.sub(lambda m: str(ids[uuid.UUID(m[0])]), value)
                row[col] = value
            if table == "stored_messages":
                addresses = parse_addresses(old["WebmailRecipientsJson"])
                addresses.update(quarantine[old["Id"]])
                account_id = old["WebmailSubmissionAccountId"]
                if account_id:
                    account = accounts[account_id]
                    row["AuthenticatedAccountId"] = ids[uuid.UUID(account_id)]
                    row["AuthenticatedAccountName"] = account["LocalPart"] + "@" + domains[account["DomainId"]]
                    row["SourceType"] = "webmail"
                for address in sorted(addresses):
                    recipient_id = snowflake_id(next_recipient)
                    result["stored_message_recipients"].append(
                        {"Id": recipient_id, "MessageId": row["Id"], "Address": address}
                    )
                    next_recipient += 1
            if table == "mailboxes":
                items = mailbox_rows[old["Id"]]
                row["MessageCount"] = len(items)
                row["UnseenCount"] = sum("\\seen" not in item["Flags"].lower().split() for item in items)
                if row["UidNext"] <= max((item["Uid"] for item in items), default=0):
                    raise ValueError("Source UIDNEXT is inconsistent")
            result[table].append(row)
    return result


def parse_addresses(raw):
    if raw is None:
        return set()
    items = json.loads(raw)
    if not isinstance(items, list) or any(
        not isinstance(value, str) or not value or len(value) > 320 for value in items
    ):
        raise ValueError("Unexpected stored recipient format")
    return set(items)


def write_plan(cursor, args, source_tables, order, target_data):
    stage = "sf_" + args.tag + "_"
    archive = "guid_" + args.tag + "_"
    prelude = (
        "SET NAMES utf8mb4;\nSET SESSION time_zone='+00:00';\n"
        "SET SESSION sql_mode='STRICT_TRANS_TABLES,NO_ENGINE_SUBSTITUTION';\n"
    )
    with (args.output / "stage.sql").open("x", encoding="utf-8", newline="\n") as sql:
        sql.write(prelude)
        for table in order:
            cursor.execute("SHOW CREATE TABLE " + identifier(args.template) + "." + identifier(table))
            ddl = cursor.fetchone()["Create Table"]
            ddl = ddl.replace("CREATE TABLE " + identifier(table), "CREATE TABLE " + identifier(stage + table), 1)
            ddl = re.sub(r"REFERENCES \x60(\w+)\x60", lambda m: "REFERENCES " + identifier(stage + m[1]), ddl)
            ddl = re.sub(r"CONSTRAINT \x60([^\x60]+)\x60", lambda m: "CONSTRAINT " + identifier(
                stage + hashlib.sha256(m[1].encode()).hexdigest()[:20]
            ), ddl)
            sql.write(ddl + ";\n")
        sql.write("START TRANSACTION;\n")
        for table in order:
            target = identifier(stage + table)
            for row in target_data[table]:
                cols = ", ".join(identifier(col) for col in row)
                placeholders = ", ".join(["%s"] * len(row))
                sql.write(cursor.mogrify(f"INSERT INTO {target} ({cols}) VALUES ({placeholders})", tuple(row.values())) + ";\n")
        sql.write("COMMIT;\n")
    swap = [(old, archive + old) for old in sorted(source_tables)]
    swap += [(stage + table, table) for table in order]
    for filename, pairs in (
        ("cutover.sql", swap),
        ("rollback.sql", [(right, left) for left, right in reversed(swap)]),
    ):
        with (args.output / filename).open("x", encoding="utf-8") as file:
            file.write("SET SESSION lock_wait_timeout = 15;\n")
            file.write("RENAME TABLE\n" + ",\n".join(
                f"  {identifier(left)} TO {identifier(right)}" for left, right in pairs
            ) + ";\n")
    counts = {table: len(target_data[table]) for table in order}
    for name, prefix in (("stage-counts.sql", stage), ("live-counts.sql", "")):
        with (args.output / name).open("x", encoding="utf-8") as file:
            file.write(" UNION ALL\n".join(
                f"SELECT '{table}', COUNT(*) FROM {identifier(prefix + table)}" for table in order
            ) + ";\n")
    (args.output / "expected-counts.tsv").write_text(
        "".join(f"{table}\t{counts[table]}\n" for table in order), encoding="utf-8"
    )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--socket", required=True)
    parser.add_argument("--source", default="app-mailserver")
    parser.add_argument("--template", default="rehearsal_template")
    parser.add_argument("--schema-sql", type=Path, required=True)
    parser.add_argument("--messages", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--tag", required=True)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-z0-9]{4,14}", args.tag):
        parser.error("--tag must contain 4 to 14 lowercase ASCII letters or digits")
    if not re.fullmatch(r"[a-zA-Z0-9_-]+", args.source):
        parser.error("Unsupported source schema")
    os.umask(0o077)
    args.output.mkdir()
    with pymysql.connect(unix_socket=args.socket, user="root", charset="utf8mb4", cursorclass=DictCursor) as db:
        with db.cursor() as cur:
            cur.execute("SET SESSION time_zone='+00:00'")
            source_tables = read_tables(cur, args.source)
            target_tables = read_tables(cur, args.template)
            order = target_order(args.schema_sql)
            if set(order) != target_tables or source_tables - target_tables != ARCHIVE_ONLY or target_tables - source_tables != DERIVED:
                raise ValueError("Unexpected source or target tables")
            source = {table: rows(cur, args.source, table) for table in source_tables}
            history = {row["MigrationId"] for row in source[HISTORY]}
            if "20260902082926_InitialMailServer2" not in history or any("Snowflake" in m for m in history):
                raise ValueError("Unexpected old migration history")
            template_history = rows(cur, args.template, HISTORY)
            if not any(row["MigrationId"].endswith("_InitialSnowflakeMailServer") for row in template_history):
                raise ValueError("Template is missing the Snowflake migration history")
            cur.execute(
                "SELECT TABLE_SCHEMA,TABLE_NAME,COLUMN_NAME,COLUMN_TYPE FROM information_schema.COLUMNS "
                "WHERE TABLE_SCHEMA IN (%s,%s)", (args.source, args.template),
            )
            source_guid_columns, target_columns = defaultdict(set), defaultdict(set)
            for row in cur.fetchall():
                table, col = row["TABLE_NAME"].lower(), row["COLUMN_NAME"]
                if row["TABLE_SCHEMA"] == args.template:
                    target_columns[table].add(col)
                elif row["COLUMN_TYPE"] == "char(36)":
                    source_guid_columns[table].add(col)
            require_quiescent(source)
            files = verified_files(source["stored_messages"], args.messages)
            ids = build_ids(source, source_guid_columns)
            target = translate(source, source_guid_columns, ids, target_columns)
            target[HISTORY] = template_history
            write_plan(cur, args, source_tables, order, target)
            (args.output / "id-map.tsv").write_text(
                "".join(f"{value}\t{number}\n" for value, number in ids.items()), encoding="utf-8"
            )
    print(f"Prepared {len(order)} target tables, {len(ids)} GUID mappings and {files} verified message files")


if __name__ == "__main__":
    main()
