import importlib.util
import pathlib
import unittest

spec = importlib.util.spec_from_file_location(
    "search_iam_provision", pathlib.Path(__file__).with_name("search_iam_provision.py")
)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class FakeKeycloak:
    def __init__(self):
        self.scopes = {}
        self.clients = {}

    def get_scope(self, name):
        return self.scopes.get(name)

    def create_scope(self, name):
        self.scopes[name] = {
            "name": name,
            "protocol": "openid-connect",
            "attributes": {"include.in.token.scope": "true"},
            "id": name,
        }

    def get_client(self, name):
        return self.clients.get(name)

    def create_client(self, client):
        self.clients[client["clientId"]] = dict(client, id=client["clientId"])

    def get_secret(self, client):
        return self.clients[client]["secret"]

    def get_optional_scopes(self, client):
        return self.clients[client].get("optionalClientScopes", [])

    def get_default_scopes(self, client):
        return self.clients[client].get("defaultClientScopes", [])

    def assign_optional_scope(self, client, scope):
        self.clients[client].setdefault("optionalClientScopes", []).append(scope)

    def remove_default_scope(self, client, scope):
        self.clients[client]["defaultClientScopes"].remove(scope)

    def remove_optional_scope(self, client, scope):
        self.clients[client]["optionalClientScopes"].remove(scope)


class ProvisionTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeKeycloak()
        self.secrets = {
            "paperless-django-search": "django-secret",
            "paperless-acl-search": "acl-secret",
        }

    def test_provisions_both_distinct_identities_and_is_idempotent(self):
        module.provision(self.api, self.secrets)
        module.provision(self.api, self.secrets)
        self.assertEqual(set(self.api.scopes), {"search.request", "search.query"})
        self.assertEqual(
            self.api.get_optional_scopes("paperless-django-search"), ["search.request"]
        )
        self.assertEqual(
            self.api.get_optional_scopes("paperless-acl-search"), ["search.query"]
        )
        self.assertEqual(
            self.api.clients["paperless-django-search"]["protocolMappers"][0]["config"][
                "included.custom.audience"
            ],
            "paperless-search-acl",
        )
        self.assertEqual(
            self.api.clients["paperless-acl-search"]["protocolMappers"][0]["config"][
                "included.custom.audience"
            ],
            "search-service",
        )

    def test_existing_conflicting_identity_is_never_overwritten(self):
        self.api.clients["paperless-django-search"] = {
            "id": "existing",
            "clientId": "paperless-django-search",
            "secret": "other",
        }
        before = dict(self.api.clients["paperless-django-search"])
        with self.assertRaises(module.ConfigurationConflict):
            module.provision(self.api, self.secrets)
        self.assertEqual(self.api.clients["paperless-django-search"], before)
        self.assertNotIn("paperless-acl-search", self.api.clients)

    def test_disabled_keycloak_default_mapper_option_is_accepted(self):
        module.provision(self.api, self.secrets)
        config = self.api.clients["paperless-django-search"]["protocolMappers"][0][
            "config"
        ]
        config["userinfo.token.claim"] = "false"
        module.provision(self.api, self.secrets)
        config["userinfo.token.claim"] = "true"
        with self.assertRaises(module.ConfigurationConflict):
            module.provision(self.api, self.secrets)

    def test_new_clients_do_not_inherit_realm_default_scopes(self):
        create = self.api.create_client

        def with_defaults(client):
            create(client)
            self.api.clients[client["clientId"]]["defaultClientScopes"] = ["profile"]
            self.api.clients[client["clientId"]]["optionalClientScopes"] = [
                "offline_access"
            ]

        self.api.create_client = with_defaults
        module.provision(self.api, self.secrets)
        self.assertEqual(self.api.get_default_scopes("paperless-django-search"), [])
        module.provision(self.api, self.secrets)

    def test_empty_and_shared_credentials_are_rejected_before_mutation(self):
        for secrets in (
            {"paperless-django-search": "", "paperless-acl-search": "x"},
            {"paperless-django-search": "same", "paperless-acl-search": "same"},
        ):
            with self.subTest(secrets=secrets), self.assertRaises(ValueError):
                module.provision(self.api, secrets)
            self.assertEqual(self.api.scopes, {})
            self.assertEqual(self.api.clients, {})

    def test_existing_scope_with_protocol_mappers_is_rejected(self):
        self.api.scopes["search.request"] = {
            "name": "search.request",
            "protocol": "openid-connect",
            "attributes": {"include.in.token.scope": "true"},
            "protocolMappers": [{"name": "unexpected"}],
        }
        with self.assertRaises(module.ConfigurationConflict):
            module.provision(self.api, self.secrets)
        self.assertNotIn("search.query", self.api.scopes)
        self.assertEqual(self.api.clients, {})


if __name__ == "__main__":
    unittest.main()
