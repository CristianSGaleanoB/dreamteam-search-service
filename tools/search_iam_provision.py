#!/usr/bin/env python3
"""Provision Search machine identities in an existing Keycloak realm."""

import argparse
import hmac
import json
import pathlib
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request

IDENTITIES = {
    "paperless-django-search": ("paperless-search-acl", "search.request"),
    "paperless-acl-search": ("search-service", "search.query"),
}


class ConfigurationConflict(Exception):
    """Existing IAM configuration differs from the Search security contract."""


def client_definition(name, secret):
    audience, _ = IDENTITIES[name]
    return {
        "clientId": name,
        "enabled": True,
        "protocol": "openid-connect",
        "publicClient": False,
        "clientAuthenticatorType": "client-secret",
        "secret": secret,
        "serviceAccountsEnabled": True,
        "standardFlowEnabled": False,
        "implicitFlowEnabled": False,
        "directAccessGrantsEnabled": False,
        "fullScopeAllowed": False,
        "defaultClientScopes": [],
        "optionalClientScopes": [],
        "protocolMappers": [
            {
                "name": "search-audience",
                "protocol": "openid-connect",
                "protocolMapper": "oidc-audience-mapper",
                "config": {
                    "included.custom.audience": audience,
                    "access.token.claim": "true",
                    "id.token.claim": "false",
                },
            }
        ],
    }


def provision(api, secrets):
    if set(secrets) != set(IDENTITIES) or any(
        not value or not value.strip() for value in secrets.values()
    ):
        raise ValueError("Both Search client credentials are required.")
    if hmac.compare_digest(*secrets.values()):
        raise ValueError("Search clients must use different credentials.")

    # Inspect every existing object before changing any configuration.
    scopes = {}
    clients = {}
    for name, (_, scope) in IDENTITIES.items():
        existing_scope = api.get_scope(scope)
        if existing_scope and (
            existing_scope.get("protocol") != "openid-connect"
            or existing_scope.get("attributes", {}).get("include.in.token.scope")
            != "true"
            or existing_scope.get("protocolMappers")
        ):
            raise ConfigurationConflict(
                "Existing Search scope has incompatible settings: " + scope
            )
        scopes[scope] = existing_scope
        current = api.get_client(name)
        clients[name] = current
        if current is None:
            continue
        expected = client_definition(name, secrets[name])
        fields = (
            "clientId",
            "enabled",
            "protocol",
            "publicClient",
            "clientAuthenticatorType",
            "serviceAccountsEnabled",
            "standardFlowEnabled",
            "implicitFlowEnabled",
            "directAccessGrantsEnabled",
            "fullScopeAllowed",
        )
        mappers = current.get("protocolMappers", [])
        mapper_config = dict(mappers[0].get("config", {})) if len(mappers) == 1 else {}
        if mapper_config.get("userinfo.token.claim") == "false":
            mapper_config.pop("userinfo.token.claim")
        if (
            any(current.get(field) != expected[field] for field in fields)
            or len(mappers) != 1
            or any(
                mappers[0].get(field) != expected["protocolMappers"][0][field]
                for field in ("name", "protocol", "protocolMapper")
            )
            or mapper_config != expected["protocolMappers"][0]["config"]
            or not hmac.compare_digest(api.get_secret(current["id"]), secrets[name])
            or api.get_default_scopes(current["id"])
            or set(api.get_optional_scopes(current["id"])) - {scope}
        ):
            raise ConfigurationConflict(
                "Existing Search client has incompatible settings: " + name
            )

    for scope, current in scopes.items():
        if current is None:
            api.create_scope(scope)
    for name, (_, scope) in IDENTITIES.items():
        if clients[name] is None:
            api.create_client(client_definition(name, secrets[name]))
            clients[name] = api.get_client(name)
            # Keycloak may apply realm-wide defaults despite empty input lists.
            for inherited in api.get_default_scopes(clients[name]["id"]):
                api.remove_default_scope(clients[name]["id"], inherited)
            for inherited in api.get_optional_scopes(clients[name]["id"]):
                api.remove_optional_scope(clients[name]["id"], inherited)
        current = clients[name]
        if scope not in api.get_optional_scopes(current["id"]):
            api.assign_optional_scope(current["id"], scope)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, new_url):
        return None


class KeycloakApi:
    def __init__(self, base_url, realm, ca_file, username, password):
        parsed = urllib.parse.urlsplit(base_url)
        if (
            parsed.scheme != "https"
            or not parsed.hostname
            or parsed.username
            or parsed.password
            or parsed.query
            or parsed.fragment
        ):
            raise ValueError(
                "Keycloak URL must be HTTPS without credentials, query or fragment."
            )
        if not realm or "/" in realm:
            raise ValueError("Invalid Keycloak realm.")
        self.base = base_url.rstrip("/")
        self.realm = urllib.parse.quote(realm, safe="")
        self.opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}),
            urllib.request.HTTPSHandler(
                context=ssl.create_default_context(cafile=ca_file)
            ),
            NoRedirect(),
        )
        self.token = None
        form = urllib.parse.urlencode(
            {
                "grant_type": "password",
                "client_id": "admin-cli",
                "username": username,
                "password": password,
            }
        ).encode()
        token = self.request(
            "POST",
            "/realms/master/protocol/openid-connect/token",
            form,
            "application/x-www-form-urlencoded",
        )
        self.token = token["access_token"]

    def request(self, method, path, body=None, content_type="application/json"):
        headers = {"Content-Type": content_type, "Accept": "application/json"}
        if self.token:
            headers["Authorization"] = "Bearer " + self.token
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
        req = urllib.request.Request(
            self.base + path, data=body, headers=headers, method=method
        )
        try:
            with self.opener.open(req, timeout=15) as response:
                data = response.read(2 * 1024 * 1024 + 1)
        except urllib.error.HTTPError as error:
            raise RuntimeError(
                "Keycloak request failed with HTTP " + str(error.code)
            ) from None
        except urllib.error.URLError:
            raise RuntimeError("Keycloak connection failed.") from None
        if len(data) > 2 * 1024 * 1024:
            raise RuntimeError("Keycloak response exceeded the limit.")
        return json.loads(data) if data else None

    def path(self, suffix):
        return "/admin/realms/" + self.realm + suffix

    def get_scope(self, name):
        scopes = self.request("GET", self.path("/client-scopes"))
        matches = [item for item in scopes if item.get("name") == name]
        if len(matches) > 1:
            raise ConfigurationConflict("Duplicate Search scope: " + name)
        return matches[0] if matches else None

    def create_scope(self, name):
        self.request(
            "POST",
            self.path("/client-scopes"),
            {
                "name": name,
                "protocol": "openid-connect",
                "attributes": {
                    "include.in.token.scope": "true",
                    "display.on.consent.screen": "false",
                },
                "protocolMappers": [],
            },
        )

    def get_client(self, name):
        clients = self.request(
            "GET", self.path("/clients?clientId=" + urllib.parse.quote(name, safe=""))
        )
        matches = [item for item in clients if item.get("clientId") == name]
        if len(matches) > 1:
            raise ConfigurationConflict("Duplicate Search client: " + name)
        return matches[0] if matches else None

    def create_client(self, client):
        self.request("POST", self.path("/clients"), client)

    def get_secret(self, client):
        return self.request(
            "GET",
            self.path(
                "/clients/" + urllib.parse.quote(client, safe="") + "/client-secret"
            ),
        )["value"]

    def get_default_scopes(self, client):
        return [
            item["name"]
            for item in self.request(
                "GET",
                self.path(
                    "/clients/"
                    + urllib.parse.quote(client, safe="")
                    + "/default-client-scopes"
                ),
            )
        ]

    def get_optional_scopes(self, client):
        return [
            item["name"]
            for item in self.request(
                "GET",
                self.path(
                    "/clients/"
                    + urllib.parse.quote(client, safe="")
                    + "/optional-client-scopes"
                ),
            )
        ]

    def assign_optional_scope(self, client, scope):
        scope_id = self.get_scope(scope)["id"]
        self.request(
            "PUT",
            self.path(
                "/clients/"
                + urllib.parse.quote(client, safe="")
                + "/optional-client-scopes/"
                + urllib.parse.quote(scope_id, safe="")
            ),
        )

    def remove_default_scope(self, client, scope):
        scope_id = self.get_scope(scope)["id"]
        self.request(
            "DELETE",
            self.path(
                "/clients/"
                + urllib.parse.quote(client, safe="")
                + "/default-client-scopes/"
                + urllib.parse.quote(scope_id, safe="")
            ),
        )

    def remove_optional_scope(self, client, scope):
        scope_id = self.get_scope(scope)["id"]
        self.request(
            "DELETE",
            self.path(
                "/clients/"
                + urllib.parse.quote(client, safe="")
                + "/optional-client-scopes/"
                + urllib.parse.quote(scope_id, safe="")
            ),
        )


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--keycloak-url", required=True)
    parser.add_argument("--realm", required=True)
    parser.add_argument("--ca-file", required=True)
    parser.add_argument("--admin-user", required=True)
    parser.add_argument("--admin-password-file", required=True)
    parser.add_argument("--django-secret-file", required=True)
    parser.add_argument("--acl-secret-file", required=True)
    args = parser.parse_args()
    try:
        password = (
            pathlib.Path(args.admin_password_file).read_text(encoding="utf-8").strip()
        )
        secrets = {
            "paperless-django-search": pathlib.Path(args.django_secret_file)
            .read_text(encoding="utf-8")
            .strip(),
            "paperless-acl-search": pathlib.Path(args.acl_secret_file)
            .read_text(encoding="utf-8")
            .strip(),
        }
        api = KeycloakApi(
            args.keycloak_url, args.realm, args.ca_file, args.admin_user, password
        )
        provision(api, secrets)
    except (
        ValueError,
        KeyError,
        OSError,
        RuntimeError,
        ConfigurationConflict,
    ) as error:
        print(str(error), file=sys.stderr)
        return 1
    print("Search service identities are configured.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
