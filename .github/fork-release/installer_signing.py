"""Validate the Windows Authenticode evidence carried by the approved installer bytes."""
import re

# The first release was already published unsigned. Grandfather its bytes only.
FIRST_TRAIN = "10.0.16"
FIRST_EXE_SHA256 = "c894cc0b717c2de9855c555d2913338396c506a716eac46388309a948c3c1971"
FIRST_INVENTORY_SHA256 = "a102be3876154152de31ac518e2e62c54dbfffad09b5bc6404e8e14c8bbca3f5"
SIGNING_RECEIPT = "evidence/installer-signing.json"


def published_unsigned_inventory(version, sha256):
    return (version, sha256) == (FIRST_TRAIN, FIRST_INVENTORY_SHA256)


def installer_digest(sums):
    exes = [value for name, value in sums.items() if name.startswith("files/") and name.endswith(".exe")]
    if len(exes) != 1:
        raise ValueError("Expected one Windows SDK installer EXE for signing verification")
    return exes[0]


def verify_authenticode(signature, digest, signer):
    """Check the Windows verifier's result for both the final bundle and its detached engine."""
    if not isinstance(signer, str) or not signer.strip() or not signer.isprintable():
        raise ValueError("Expected the reviewed Authenticode signer subject")
    if not isinstance(signature, dict):
        raise ValueError("Missing Windows Authenticode evidence")
    for label, item in (("bundle", signature), ("engine", signature.get("engine"))):
        if not isinstance(item, dict) or item.get("status") != "Valid" or item.get("signer") != signer:
            raise ValueError(f"Windows installer {label} needs a valid signature from the reviewed signer")
        timestamp = item.get("timestamp")
        if not isinstance(timestamp, str) or not timestamp.strip() or not timestamp.isprintable():
            raise ValueError(f"Windows installer {label} has no timestamp signer")
        reported_digest = item.get("sha256")
        if not isinstance(reported_digest, str) or not re.fullmatch(r"[a-fA-F0-9]{64}", reported_digest):
            raise ValueError(f"Invalid Windows installer {label} SHA-256")
    if signature["sha256"].lower() != digest or signature["engine"]["sha256"].lower() == digest:
        raise ValueError("Windows Authenticode evidence does not match the final EXE and detached engine")
