#!/usr/bin/env python3
"""Integration verification for Keycloak OIDC + Enquete.Server SignalR Hub (LongPolling JSON v1).

Uses Python 3 standard library only. Never prints tokens or passwords.
"""

import json
import os
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

RECORD_SEPARATOR = "\x1e"


def redact_secrets(text, secrets):
    """Mask sensitive strings and their URL-encoded forms from logs/exceptions."""
    if not text:
        return text
    sanitized = str(text)
    for secret in secrets:
        if not secret:
            continue
        sanitized = sanitized.replace(secret, "[REDACTED]")
        encoded = urllib.parse.quote(secret, safe="")
        if encoded:
            sanitized = sanitized.replace(encoded, "[REDACTED]")
    return sanitized


def http_request(method, url, body=None, headers=None, timeout=15.0, secrets=None):
    """Execute an HTTP request and return (status_code, response_bytes)."""
    req_headers = dict(headers or {})
    request = urllib.request.Request(url=url, data=body, headers=req_headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return response.getcode(), response.read()
    except urllib.error.HTTPError as exc:
        try:
            err_body = exc.read()
        finally:
            exc.close()
        return exc.code, err_body
    except (urllib.error.URLError, TimeoutError, OSError) as exc:
        safe_err = redact_secrets(str(exc), secrets or [])
        raise RuntimeError(f"HTTP {method} failed: {safe_err}") from None


def parse_signalr_frames(raw_bytes):
    """Decode SignalR JSON v1 frames delimited by ASCII Record Separator (0x1E)."""
    if not raw_bytes:
        return []
    text = raw_bytes.decode("utf-8")
    frames = []
    for segment in text.split(RECORD_SEPARATOR):
        if not segment:
            continue
        parsed = json.loads(segment)
        if not isinstance(parsed, dict):
            raise RuntimeError("Unexpected non-object SignalR frame.")
        frames.append(parsed)
    return frames


def validate_ping_result(result, expected_username):
    """Validate PingResponse payload returned by EnqueteHub.PingAsync."""
    if not isinstance(result, dict):
        raise RuntimeError("PingAsync result is not a JSON object.")

    user_id = result.get("userId")
    if not isinstance(user_id, str) or not user_id.strip():
        raise RuntimeError("PingAsync result.userId must be a non-empty string.")

    user_name = result.get("userName")
    if not isinstance(user_name, str) or user_name.strip().lower() != expected_username.strip().lower():
        raise RuntimeError(
            f"PingAsync result.userName mismatch: expected '{expected_username}', got '{user_name}'."
        )

    roles = result.get("roles")
    if not isinstance(roles, list):
        raise RuntimeError("PingAsync result.roles must be a list.")
    if "enqueteur" not in roles:
        raise RuntimeError(f"PingAsync result.roles missing 'enqueteur': {roles}")
    for forbidden_role in ("maitre_du_jeu", "agent_double", "analyste"):
        if forbidden_role in roles:
            raise RuntimeError(f"PingAsync result.roles contains unexpected role '{forbidden_role}': {roles}")

    if "habilitationLevel" in result:
        habilitation = result["habilitationLevel"]
    else:
        habilitation = result.get("habilitation")
    if type(habilitation) is not int or habilitation != 1:
        raise RuntimeError(f"PingAsync habilitation must equal 1, got {habilitation!r}.")

    groups = result.get("groups")
    if not isinstance(groups, list):
        raise RuntimeError("PingAsync result.groups must be a list.")
    for required_group in ("role:enqueteur", "hab:0", "hab:1"):
        if required_group not in groups:
            raise RuntimeError(f"PingAsync result.groups missing '{required_group}': {groups}")
    for forbidden_group in ("hab:2", "hab:3", "role:maitre_du_jeu"):
        if forbidden_group in groups:
            raise RuntimeError(f"PingAsync result.groups contains unexpected group '{forbidden_group}': {groups}")


def run_verification(secrets):
    keycloak_base_url = os.environ.get("KEYCLOAK_BASE_URL", "http://localhost:8080").rstrip("/")
    keycloak_realm = os.environ.get("KEYCLOAK_REALM", "enquete")
    keycloak_client_id = os.environ.get("KEYCLOAK_CLIENT_ID", "enquete-client")
    keycloak_username = os.environ.get("KEYCLOAK_USERNAME", "enqueteur1")
    keycloak_password = os.environ.get("KEYCLOAK_PASSWORD", "Enqueteur123!")
    server_base_url = os.environ.get("SERVER_BASE_URL", "http://localhost:5244").rstrip("/")

    secrets.append(keycloak_password)

    # 1. Server healthcheck
    health_status, health_body = http_request("GET", f"{server_base_url}/health", secrets=secrets)
    if health_status != 200:
        raise RuntimeError(f"GET /health returned HTTP {health_status}, expected 200.")
    health_json = json.loads(health_body.decode("utf-8"))
    if health_json.get("status") != "ok":
        raise RuntimeError(f"GET /health unexpected payload: {health_json}")
    print("[1/8] GET /health -> 200 (status=ok)")

    # 2. Reject negotiate without token
    negotiate_url = f"{server_base_url}/hubs/enquete/negotiate?negotiateVersion=1"
    unauth_status, _ = http_request("POST", negotiate_url, body=b"", secrets=secrets)
    if unauth_status != 401:
        raise RuntimeError(f"Unauthenticated negotiate returned HTTP {unauth_status}, expected 401.")
    print("[2/8] POST /hubs/enquete/negotiate (no token) -> 401")

    # 3. Reject negotiate with forged token
    forged_url = f"{negotiate_url}&access_token=invalid.jwt.token"
    forged_status, _ = http_request("POST", forged_url, body=b"", secrets=secrets)
    if forged_status != 401:
        raise RuntimeError(f"Forged token negotiate returned HTTP {forged_status}, expected 401.")
    print("[3/8] POST /hubs/enquete/negotiate (forged token) -> 401")

    # 4. Obtain real OIDC JWT from Keycloak
    token_url = f"{keycloak_base_url}/realms/{urllib.parse.quote(keycloak_realm, safe='')}/protocol/openid-connect/token"
    token_form = urllib.parse.urlencode(
        {
            "grant_type": "password",
            "client_id": keycloak_client_id,
            "username": keycloak_username,
            "password": keycloak_password,
        }
    ).encode("utf-8")
    token_status, token_body = http_request(
        "POST",
        token_url,
        body=token_form,
        headers={"Content-Type": "application/x-www-form-urlencoded"},
        secrets=secrets,
    )
    if token_status != 200:
        raise RuntimeError(f"Keycloak token endpoint returned HTTP {token_status}, expected 200.")

    token_payload = json.loads(token_body.decode("utf-8"))
    access_token = token_payload.get("access_token")
    refresh_token = token_payload.get("refresh_token")
    if isinstance(refresh_token, str) and refresh_token:
        secrets.append(refresh_token)
    if not isinstance(access_token, str) or not access_token:
        raise RuntimeError("Keycloak token response missing valid access_token.")
    secrets.append(access_token)
    print(f"[4/8] Keycloak OIDC token acquired for user '{keycloak_username}'")

    # 5. Authenticated SignalR negotiate
    encoded_token = urllib.parse.quote(access_token, safe="")
    auth_negotiate_url = f"{negotiate_url}&access_token={encoded_token}"
    neg_status, neg_body = http_request("POST", auth_negotiate_url, body=b"", secrets=secrets)
    if neg_status != 200:
        raise RuntimeError(f"Authenticated negotiate returned HTTP {neg_status}, expected 200.")
    neg_payload = json.loads(neg_body.decode("utf-8"))
    connection_token = neg_payload.get("connectionToken") or neg_payload.get("connectionId")
    if not isinstance(connection_token, str) or not connection_token:
        raise RuntimeError("Negotiate response missing connectionToken/connectionId.")
    encoded_conn_token = urllib.parse.quote(connection_token, safe="")
    print("[5/8] POST /hubs/enquete/negotiate (authenticated) -> 200")

    hub_url = f"{server_base_url}/hubs/enquete?id={encoded_conn_token}&access_token={encoded_token}"

    try:
        # 6. SignalR LongPolling JSON v1 handshake
        handshake_payload = ('{"protocol":"json","version":1}' + RECORD_SEPARATOR).encode("utf-8")
        hs_status, hs_body = http_request(
            "POST",
            hub_url,
            body=handshake_payload,
            headers={"Content-Type": "text/plain; charset=utf-8"},
            secrets=secrets,
        )
        if hs_status != 200:
            raise RuntimeError(f"SignalR handshake POST returned HTTP {hs_status}, expected 200.")

        buffered_frames = parse_signalr_frames(hs_body)
        handshake_confirmed = False
        remaining_after_hs = []
        for frame in buffered_frames:
            if not handshake_confirmed and "type" not in frame:
                if frame.get("error"):
                    raise RuntimeError(f"SignalR handshake error: {frame.get('error')}")
                handshake_confirmed = True
            else:
                remaining_after_hs.append(frame)

        buffered_frames = remaining_after_hs
        if not handshake_confirmed:
            for _ in range(5):
                poll_status, poll_body = http_request("GET", hub_url, timeout=15.0, secrets=secrets)
                if poll_status == 204:
                    raise RuntimeError("SignalR connection closed (204) before handshake response.")
                if poll_status != 200:
                    raise RuntimeError(f"SignalR handshake GET returned HTTP {poll_status}, expected 200.")

                frames = parse_signalr_frames(poll_body)
                for frame in frames:
                    if not handshake_confirmed and "type" not in frame:
                        if frame.get("error"):
                            raise RuntimeError(f"SignalR handshake error: {frame.get('error')}")
                        handshake_confirmed = True
                    else:
                        buffered_frames.append(frame)
                if handshake_confirmed:
                    break
                time.sleep(0.1)

        if not handshake_confirmed:
            raise RuntimeError("Did not receive SignalR JSON v1 handshake acknowledgment '{}'.")
        print("[6/8] SignalR LongPolling JSON v1 handshake confirmed")

        # 7. Invoke PingAsync and validate response
        ping_payload = (
            '{"type":1,"invocationId":"ping-1","target":"PingAsync","arguments":[]}' + RECORD_SEPARATOR
        ).encode("utf-8")
        inv_status, inv_body = http_request(
            "POST",
            hub_url,
            body=ping_payload,
            headers={"Content-Type": "text/plain; charset=utf-8"},
            secrets=secrets,
        )
        if inv_status != 200:
            raise RuntimeError(f"SignalR PingAsync invocation POST returned HTTP {inv_status}, expected 200.")

        buffered_frames.extend(parse_signalr_frames(inv_body))

        ping_validated = False
        poll_attempt = 0
        while not ping_validated:
            while buffered_frames:
                frame = buffered_frames.pop(0)
                if "type" not in frame:
                    if frame.get("error"):
                        raise RuntimeError(f"SignalR handshake error frame: {frame.get('error')}")
                    continue
                msg_type = frame.get("type")
                if msg_type == 6:
                    continue
                if msg_type == 7:
                    raise RuntimeError(f"SignalR connection closed by server: {frame.get('error') or 'no reason'}")
                if msg_type == 3 and frame.get("invocationId") == "ping-1":
                    if frame.get("error"):
                        raise RuntimeError(f"PingAsync returned hub error: {frame.get('error')}")
                    validate_ping_result(frame.get("result"), keycloak_username)
                    ping_validated = True
                    break

            if ping_validated:
                break

            poll_attempt += 1
            if poll_attempt > 15:
                raise RuntimeError("Timed out waiting for SignalR PingAsync completion frame (ping-1).")

            poll_status, poll_body = http_request("GET", hub_url, timeout=15.0, secrets=secrets)
            if poll_status == 204:
                raise RuntimeError("SignalR connection closed (204) before PingAsync response.")
            if poll_status != 200:
                raise RuntimeError(f"SignalR poll GET returned HTTP {poll_status}, expected 200.")

            buffered_frames.extend(parse_signalr_frames(poll_body))

        print("[7/8] SignalR PingAsync verified (userId, userName, roles, habilitation=1, groups)")
    finally:
        # 8. Clean close
        try:
            close_status, _ = http_request("DELETE", hub_url, timeout=5.0, secrets=secrets)
            if close_status not in (200, 202, 204, 404):
                print(f"[8/8] DELETE /hubs/enquete returned HTTP {close_status}", file=sys.stderr)
            else:
                print(f"[8/8] DELETE /hubs/enquete -> {close_status}")
        except RuntimeError as exc:
            print(f"[8/8] SignalR close warning: {redact_secrets(str(exc), secrets)}", file=sys.stderr)

    print("SUCCESS: Keycloak OIDC + SignalR hub authentication and claims propagation verified.")
    return 0


def main():
    secrets = []
    try:
        return run_verification(secrets)
    except Exception as exc:
        print(f"ERROR: {redact_secrets(str(exc), secrets)}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
