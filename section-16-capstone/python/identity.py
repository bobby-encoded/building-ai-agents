from __future__ import annotations

import base64
import json
import sys
import time
from dataclasses import dataclass
from pathlib import Path

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.asymmetric.utils import decode_dss_signature, encode_dss_signature

AUDIENCE = "ladle-loom-desk"
CUSTOMER_SCOPES = ["orders:read", "refunds:request"]
APPROVER_SCOPES = ["refunds:approve"]


def b64(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def unb64(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


@dataclass(frozen=True)
class Claims:
    subject: str
    scopes: tuple[str, ...]
    expires: int


class IdentityProvider:

    def __init__(self, private_pem: bytes | None = None) -> None:
        self._key = (serialization.load_pem_private_key(private_pem, None) if private_pem
                     else ec.generate_private_key(ec.SECP256R1()))

    def public_pem(self) -> bytes:
        return self._key.public_key().public_bytes(serialization.Encoding.PEM,
                                                   serialization.PublicFormat.SubjectPublicKeyInfo)

    def private_pem(self) -> bytes:
        return self._key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
                                       serialization.NoEncryption())

    def issue(self, subject: str, scopes: list[str], expires: int, audience: str = AUDIENCE) -> str:
        header = b64(json.dumps({"alg": "ES256", "typ": "JWT"}, separators=(",", ":")).encode())
        payload = b64(json.dumps({"sub": subject, "scope": " ".join(scopes), "aud": audience, "exp": expires},
                                 separators=(",", ":")).encode())
        der = self._key.sign(f"{header}.{payload}".encode(), ec.ECDSA(hashes.SHA256()))
        r, s = decode_dss_signature(der)
        return f"{header}.{payload}.{b64(r.to_bytes(32, 'big') + s.to_bytes(32, 'big'))}"


class Verifier:

    def __init__(self, public_pem: bytes) -> None:
        self._public = serialization.load_pem_public_key(public_pem)

    def verify(self, token: str, now: int, audience: str = AUDIENCE) -> tuple[Claims | None, str]:
        try:
            header, payload, signature = token.split(".")
            raw = unb64(signature)
            head = json.loads(unb64(header))
            if len(raw) != 64 or not isinstance(head, dict) or head.get("alg") != "ES256":
                return None, "not an ES256 token"
            der = encode_dss_signature(int.from_bytes(raw[:32], "big"), int.from_bytes(raw[32:], "big"))
            self._public.verify(der, f"{header}.{payload}".encode(), ec.ECDSA(hashes.SHA256()))
            body = json.loads(unb64(payload))
            if not isinstance(body, dict):
                return None, "malformed token"
        except InvalidSignature:
            return None, "bad signature"
        except (ValueError, TypeError, json.JSONDecodeError):
            return None, "malformed token"
        if body.get("aud") != audience:
            return None, "token is for another service"
        expires = body.get("exp")
        if not isinstance(expires, int) or isinstance(expires, bool) or expires <= now:
            return None, "token expired"
        return Claims(str(body.get("sub", "")), tuple(str(body.get("scope", "")).split()), body["exp"]), ""


def main(args: list[str]) -> None:
    if args[:1] == ["keygen"] and len(args) == 2:
        folder = Path(args[1])
        folder.mkdir(parents=True, exist_ok=True)
        idp = IdentityProvider()
        (folder / "idp-private.pem").write_bytes(idp.private_pem())
        (folder / "idp-public.pem").write_bytes(idp.public_pem())
        print(f"wrote {folder / 'idp-private.pem'} (keep it out of the desk) and {folder / 'idp-public.pem'}")
    elif args[:1] == ["token"] and len(args) == 4:
        idp = IdentityProvider(Path(args[1]).read_bytes())
        scopes = APPROVER_SCOPES if args[3] == "approver" else CUSTOMER_SCOPES
        print(idp.issue(args[2], scopes, int(time.time()) + 15 * 60))
    else:
        print("usage: identity.py keygen DIR | identity.py token PRIVATE_PEM NAME customer|approver")
        sys.exit(2)


if __name__ == "__main__":
    main(sys.argv[1:])
