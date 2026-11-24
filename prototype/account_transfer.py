"""Versioned, credential-free account catalog transfer AND optional full-library zip bundles."""

import hashlib
import json
import os
import tempfile
import zipfile
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath

from core import DomainError, email_key, label, quota_snapshot
from login_backup import checked

FORMAT = "agytools.accounts"
VERSION = 1
BUNDLE_FORMAT = "agytools.bundle"
BUNDLE_VERSION = 1


def _email_hash(email: str) -> str:
    return hashlib.sha256(email.strip().casefold().encode("utf-8")).hexdigest()[:24]


def _validate_zip_entry_name(name: str) -> None:
    if not name or name.startswith(("/", "\\")) or ":" in name:
        raise DomainError("invalid_bundle", "Archive contains an illegal path.")
    parts = PurePosixPath(name.replace("\\", "/")).parts
    if ".." in parts:
        raise DomainError("invalid_bundle", "Archive contains a path traversal entry.")


def export_catalog(state, target, *, replace=False):
    entries = state.catalog()
    payload = {"format": FORMAT, "version": VERSION, "accounts": entries}
    try:
        content = json.dumps(payload, ensure_ascii=False, indent=2, allow_nan=False) + "\n"
        if not replace:
            with Path(target).open("x", encoding="utf-8", newline="\n") as stream:
                stream.write(content)
        else:
            target = Path(target)
            tmp = tempfile.NamedTemporaryFile(dir=target.parent, delete=False)
            try:
                with tmp:
                    tmp.write(content.encode("utf-8"))
                    tmp.flush()
                    os.fsync(tmp.fileno())
                os.replace(tmp.name, target)
            finally:
                Path(tmp.name).unlink(missing_ok=True)
    except FileExistsError:
        raise DomainError("export_exists", "Choose a new file; export never replaces an existing file.") from None
    except OSError:
        raise DomainError("export_unavailable", "Could not write the account catalog.") from None
    return {"exported": len(entries)}


def read_catalog(source):
    try:
        obj = json.loads(Path(source).read_text(encoding="utf-8-sig"))
    except (ValueError, UnicodeError):
        raise DomainError("invalid_catalog", "Expected an AgyTools account catalog in UTF-8 JSON.") from None
    except OSError:
        raise DomainError("import_unavailable", "Could not read the account catalog.") from None
    return _parse_catalog_object(obj)


def _parse_catalog_object(obj):
    if (not isinstance(obj, dict) or set(obj) != {"format", "version", "accounts"}
            or obj["format"] != FORMAT or type(obj["version"]) is not int or obj["version"] != VERSION
            or not isinstance(obj["accounts"], list)):
        raise DomainError("invalid_catalog", "Expected version 1 of the AgyTools account catalog.")
    entries = []
    emails = set()
    for idx, item in enumerate(obj["accounts"], 1):
        try:
            if not isinstance(item, dict) or set(item) != {"email", "alias"}:
                raise DomainError("invalid_entry", "Only email and alias are allowed.")
            email = email_key(item["email"])
            alias = label(item["alias"])
            if email in emails:
                raise DomainError("duplicate_entry", "The same email appears more than once.")
        except DomainError as exc:
            raise DomainError("invalid_catalog", f"Record {idx}: {exc}") from None
        emails.add(email)
        entries.append((email, alias))
    return entries


def import_catalog(state, source):
    return state.merge_catalog(read_catalog(source))


def export_bundle(state, library, target, *, include_profiles=False, include_snapshots=True, replace=False):
    """Export accounts, optional quota caches, and optional login profiles into a single atomic .zip."""
    target = Path(target)
    if not replace and target.exists():
        raise DomainError("export_exists", "Choose a new file; export never replaces an existing file.")
    accounts = state.accounts()["accounts"]
    if not accounts:
        raise DomainError("export_empty", "No accounts available to export.")
    catalog_doc = {
        "format": FORMAT,
        "version": VERSION,
        "accounts": [{"email": row["email"], "alias": row["alias"]} for row in accounts],
    }
    managed = library.options()[2] if include_profiles else {}
    profile_count = 0
    snapshot_count = 0
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp_fd, tmp_name = tempfile.mkstemp(dir=target.parent, prefix=".agy-bundle-", suffix=".tmp")
    os.close(tmp_fd)
    tmp_path = Path(tmp_name)
    try:
        with zipfile.ZipFile(tmp_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr("catalog.json", json.dumps(catalog_doc, ensure_ascii=False, indent=2) + "\n")
            for row in accounts:
                email = row["email"]
                key = _email_hash(email)
                if include_snapshots and row.get("snapshot"):
                    zf.writestr(
                        f"snapshots/{key}.json",
                        json.dumps({"email": email, "snapshot": row["snapshot"]}, ensure_ascii=False, indent=2) + "\n",
                    )
                    snapshot_count += 1
                if include_profiles and email in managed:
                    payload = library.load(email)
                    zf.writestr(
                        f"profiles/{key}.json",
                        json.dumps(payload, ensure_ascii=False, indent=2) + "\n",
                    )
                    profile_count += 1
            manifest = {
                "format": BUNDLE_FORMAT,
                "version": BUNDLE_VERSION,
                "exported_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                "account_count": len(accounts),
                "snapshot_count": snapshot_count,
                "profile_count": profile_count,
                "includes_profiles": bool(include_profiles),
                "includes_snapshots": bool(include_snapshots),
            }
            zf.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2) + "\n")
        if replace:
            os.replace(tmp_path, target)
        else:
            try:
                os.link(tmp_path, target)
                tmp_path.unlink(missing_ok=True)
            except FileExistsError:
                raise DomainError("export_exists", "Choose a new file; export never replaces an existing file.") from None
            except OSError:
                if target.exists():
                    raise DomainError("export_exists", "Choose a new file; export never replaces an existing file.") from None
                os.replace(tmp_path, target)
    except DomainError:
        tmp_path.unlink(missing_ok=True)
        raise
    except OSError:
        tmp_path.unlink(missing_ok=True)
        raise DomainError("export_unavailable", "Could not write the account bundle.") from None
    finally:
        tmp_path.unlink(missing_ok=True)
    return {
        "accounts": len(accounts),
        "snapshots": snapshot_count,
        "profiles": profile_count,
        "file": str(target),
    }


def inspect_bundle(source):
    """Read and validate a .zip bundle without writing any local state."""
    source = Path(source)
    if not source.is_file():
        raise DomainError("import_unavailable", "Could not find the selected bundle file.")
    try:
        with zipfile.ZipFile(source, "r") as zf:
            names = zf.namelist()
            for name in names:
                _validate_zip_entry_name(name)
            if "manifest.json" not in names or "catalog.json" not in names:
                raise DomainError("invalid_bundle", "Bundle is missing manifest.json or catalog.json.")
            manifest = json.loads(zf.read("manifest.json").decode("utf-8"))
            if (not isinstance(manifest, dict) or manifest.get("format") != BUNDLE_FORMAT
                    or manifest.get("version") != BUNDLE_VERSION):
                raise DomainError("invalid_bundle", "Unsupported AgyTools bundle version.")
            catalog_entries = _parse_catalog_object(json.loads(zf.read("catalog.json").decode("utf-8")))
            profile_emails = []
            for name in names:
                if name.startswith("profiles/") and name.endswith(".json"):
                    raw = zf.read(name)
                    if len(raw) > 65536:
                        raise DomainError("invalid_bundle", "Profile entry exceeds size limit.")
                    doc = checked(json.loads(raw.decode("utf-8")))
                    profile_emails.append(doc["email"])
            snapshot_count = sum(1 for n in names if n.startswith("snapshots/") and n.endswith(".json"))
    except DomainError:
        raise
    except (zipfile.BadZipFile, ValueError, UnicodeError):
        raise DomainError("invalid_bundle", "The selected file is not a valid AgyTools zip bundle.") from None
    except OSError:
        raise DomainError("import_unavailable", "Could not read the account bundle.") from None
    return {
        "accounts": len(catalog_entries),
        "profiles": len(profile_emails),
        "snapshots": snapshot_count,
        "exported_utc": manifest.get("exported_utc"),
        "profile_emails": sorted(set(profile_emails)),
    }


def import_bundle(state, library, source, *, import_profiles=False, overwrite_profiles=False):
    """Import catalog, optional quota caches, and optional login profiles from a validated .zip bundle."""
    inspect_bundle(source)
    added_profiles = 0
    updated_profiles = 0
    skipped_profiles = 0
    imported_snapshots = 0
    with zipfile.ZipFile(Path(source), "r") as zf:
        catalog_entries = _parse_catalog_object(json.loads(zf.read("catalog.json").decode("utf-8")))
        catalog_result = state.merge_catalog(catalog_entries)

        for name in zf.namelist():
            if name.startswith("snapshots/") and name.endswith(".json"):
                try:
                    item = json.loads(zf.read(name).decode("utf-8"))
                    email = email_key(item.get("email"))
                    snap = item.get("snapshot")
                    if not isinstance(snap, dict) or not snap.get("captured_at"):
                        continue
                    cleaned = {
                        "captured_at": str(snap["captured_at"]),
                        "plan_tier": snap.get("plan_tier") if isinstance(snap.get("plan_tier"), str) else None,
                        "conversation_id": snap.get("conversation_id") if isinstance(snap.get("conversation_id"), str) else None,
                        "quota": quota_snapshot(snap.get("quota")),
                    }
                    if cleaned["quota"]:
                        with state.connect() as db:
                            db.execute("BEGIN IMMEDIATE")
                            before = db.execute("SELECT snapshot FROM accounts WHERE email=?", (email,)).fetchone()
                            state._record_quota(db, email, cleaned)
                            after = db.execute("SELECT snapshot FROM accounts WHERE email=?", (email,)).fetchone()
                            if after and after["snapshot"] != (before["snapshot"] if before else None):
                                imported_snapshots += 1
                except (DomainError, ValueError, UnicodeError):
                    continue

        if import_profiles:
            existing_profiles = set(library.options()[2])
            for name in zf.namelist():
                if name.startswith("profiles/") and name.endswith(".json"):
                    doc = checked(json.loads(zf.read(name).decode("utf-8")))
                    existed = doc["email"] in existing_profiles
                    try:
                        changed = library.save(doc, imported=True, overwrite_imported=overwrite_profiles)
                        if changed:
                            if existed:
                                updated_profiles += 1
                            else:
                                added_profiles += 1
                        else:
                            skipped_profiles += 1
                    except DomainError as exc:
                        if exc.code == "profile_exists":
                            skipped_profiles += 1
                        else:
                            raise
    return {
        "accounts_added": catalog_result["added"],
        "accounts_existing": catalog_result["skipped_existing"],
        "snapshots_imported": imported_snapshots,
        "profiles_added": added_profiles,
        "profiles_updated": updated_profiles,
        "profiles_skipped": skipped_profiles,
    }
