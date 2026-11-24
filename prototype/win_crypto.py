"""Pure-ctypes Windows Credential Manager, DPAPI, and named synchronization primitives.

Eliminates any runtime dependency on pywin32 while keeping exact UTF-8 byte fidelity
for AGY's Windows Credential Manager entry and CurrentUser-scoped DPAPI encryption.
"""

import ctypes
import os
from ctypes import wintypes

CRED_TYPE_GENERIC = 1
ERROR_NOT_FOUND = 1168
CRYPTPROTECT_UI_FORBIDDEN = 0x1


class _CredentialAttributeW(ctypes.Structure):
    _fields_ = [
        ("Keyword", wintypes.LPWSTR),
        ("Flags", wintypes.DWORD),
        ("ValueSize", wintypes.DWORD),
        ("Value", ctypes.POINTER(wintypes.BYTE)),
    ]


class CredentialW(ctypes.Structure):
    _fields_ = [
        ("Flags", wintypes.DWORD),
        ("Type", wintypes.DWORD),
        ("TargetName", wintypes.LPWSTR),
        ("Comment", wintypes.LPWSTR),
        ("LastWritten", wintypes.FILETIME),
        ("CredentialBlobSize", wintypes.DWORD),
        ("CredentialBlob", ctypes.POINTER(wintypes.BYTE)),
        ("Persist", wintypes.DWORD),
        ("AttributeCount", wintypes.DWORD),
        ("Attributes", ctypes.POINTER(_CredentialAttributeW)),
        ("TargetAlias", wintypes.LPWSTR),
        ("UserName", wintypes.LPWSTR),
    ]


class DataBlob(ctypes.Structure):
    _fields_ = [
        ("cbData", wintypes.DWORD),
        ("pbData", ctypes.POINTER(ctypes.c_char)),
    ]


def _advapi32():
    if os.name != "nt":
        raise OSError("Windows Credential Manager is only available on Windows.")
    return ctypes.WinDLL("advapi32", use_last_error=True)


def read_generic_credential(target: str) -> dict | None:
    """Read a Windows Generic Credential as raw UTF-8 text + metadata, or None if absent."""
    dll = _advapi32()
    read_fn = dll.CredReadW
    read_fn.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.POINTER(ctypes.POINTER(CredentialW))]
    read_fn.restype = wintypes.BOOL
    free_fn = dll.CredFree
    free_fn.argtypes = [ctypes.c_void_p]
    free_fn.restype = None

    ptr = ctypes.POINTER(CredentialW)()
    if not read_fn(target, CRED_TYPE_GENERIC, 0, ctypes.byref(ptr)):
        err = ctypes.get_last_error()
        if err == ERROR_NOT_FOUND:
            return None
        raise OSError(err, f"CredReadW failed (error {err})")
    try:
        rec = ptr.contents
        if rec.AttributeCount or rec.Flags or rec.TargetAlias:
            raise ValueError("Unsupported AGY credential metadata.")
        size = int(rec.CredentialBlobSize)
        raw = ctypes.string_at(rec.CredentialBlob, size) if size and rec.CredentialBlob else b""
        data = raw.decode("utf-8")
        return {
            "data": data,
            "user": rec.UserName,
            "persist": int(rec.Persist),
            "comment": rec.Comment,
        }
    finally:
        free_fn(ptr)


def write_generic_credential(target: str, item: dict, *, cred_type: int = CRED_TYPE_GENERIC) -> None:
    """Write exact UTF-8 bytes into Windows Generic Credential Manager."""
    dll = _advapi32()
    write_fn = dll.CredWriteW
    write_fn.argtypes = [ctypes.POINTER(CredentialW), wintypes.DWORD]
    write_fn.restype = wintypes.BOOL

    raw = item["data"].encode("utf-8")
    buf = (wintypes.BYTE * len(raw)).from_buffer_copy(raw)
    rec = CredentialW(
        Type=cred_type,
        TargetName=target,
        Comment=item["comment"],
        CredentialBlobSize=len(raw),
        CredentialBlob=buf,
        Persist=item["persist"],
        UserName=item["user"],
    )
    if not write_fn(ctypes.byref(rec), 0):
        err = ctypes.get_last_error()
        raise OSError(err, f"CredWriteW failed (error {err})")


def delete_generic_credential(target: str) -> bool:
    """Delete a Windows Generic Credential; returns False if not found or failed."""
    dll = _advapi32()
    delete_fn = dll.CredDeleteW
    delete_fn.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD]
    delete_fn.restype = wintypes.BOOL
    return bool(delete_fn(target, CRED_TYPE_GENERIC, 0))


def dpapi_protect(plaintext: bytes, entropy: bytes | None = None) -> bytes:
    """Encrypt bytes using Windows DPAPI bound to the current Windows user."""
    if os.name != "nt":
        raise OSError("DPAPI is only available on Windows.")
    crypt32 = ctypes.WinDLL("crypt32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    protect = crypt32.CryptProtectData
    protect.argtypes = [
        ctypes.POINTER(DataBlob), wintypes.LPCWSTR, ctypes.POINTER(DataBlob),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(DataBlob),
    ]
    protect.restype = wintypes.BOOL
    local_free = kernel32.LocalFree
    local_free.argtypes = [ctypes.c_void_p]
    local_free.restype = ctypes.c_void_p

    in_buf = ctypes.create_string_buffer(plaintext, len(plaintext))
    blob_in = DataBlob(len(plaintext), ctypes.cast(in_buf, ctypes.POINTER(ctypes.c_char)))
    entropy_ref = None
    entropy_buf = None
    if entropy is not None:
        entropy_buf = ctypes.create_string_buffer(entropy, len(entropy))
        entropy_blob = DataBlob(len(entropy), ctypes.cast(entropy_buf, ctypes.POINTER(ctypes.c_char)))
        entropy_ref = ctypes.byref(entropy_blob)
    blob_out = DataBlob()
    if not protect(ctypes.byref(blob_in), None, entropy_ref, None, None, CRYPTPROTECT_UI_FORBIDDEN, ctypes.byref(blob_out)):
        err = ctypes.get_last_error()
        raise OSError(err, f"CryptProtectData failed (error {err})")
    try:
        return ctypes.string_at(blob_out.pbData, blob_out.cbData)
    finally:
        local_free(blob_out.pbData)


def dpapi_unprotect(ciphertext: bytes, entropy: bytes | None = None) -> bytes:
    """Decrypt bytes previously protected with dpapi_protect under the same Windows user."""
    if os.name != "nt":
        raise OSError("DPAPI is only available on Windows.")
    crypt32 = ctypes.WinDLL("crypt32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    unprotect = crypt32.CryptUnprotectData
    unprotect.argtypes = [
        ctypes.POINTER(DataBlob), ctypes.POINTER(wintypes.LPWSTR), ctypes.POINTER(DataBlob),
        ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(DataBlob),
    ]
    unprotect.restype = wintypes.BOOL
    local_free = kernel32.LocalFree
    local_free.argtypes = [ctypes.c_void_p]
    local_free.restype = ctypes.c_void_p

    in_buf = ctypes.create_string_buffer(ciphertext, len(ciphertext))
    blob_in = DataBlob(len(ciphertext), ctypes.cast(in_buf, ctypes.POINTER(ctypes.c_char)))
    entropy_ref = None
    entropy_buf = None
    if entropy is not None:
        entropy_buf = ctypes.create_string_buffer(entropy, len(entropy))
        entropy_blob = DataBlob(len(entropy), ctypes.cast(entropy_buf, ctypes.POINTER(ctypes.c_char)))
        entropy_ref = ctypes.byref(entropy_blob)
    blob_out = DataBlob()
    if not unprotect(ctypes.byref(blob_in), None, entropy_ref, None, None, CRYPTPROTECT_UI_FORBIDDEN, ctypes.byref(blob_out)):
        err = ctypes.get_last_error()
        raise OSError(err, f"CryptUnprotectData failed (error {err})")
    try:
        return ctypes.string_at(blob_out.pbData, blob_out.cbData)
    finally:
        local_free(blob_out.pbData)
