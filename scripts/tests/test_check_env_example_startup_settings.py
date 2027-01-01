"""Unit tests for check-env-example-startup-settings.py (an env file lists every setting its services need to start).

Runs the script as a subprocess against a small repository tree written to a temp directory (`--root`), and once
against this repository's own tree. Needs PyYAML, which the `coverage-scripts` CI job installs.
"""
import importlib.util
import os
import subprocess
import sys
import tempfile
import unittest

_HERE = os.path.dirname(os.path.abspath(__file__))
_SCRIPT = os.path.join(_HERE, os.pardir, "check-env-example-startup-settings.py")
_REPO = os.path.normpath(os.path.join(_HERE, os.pardir, os.pardir))

# The shape of the Api's production check in Program.cs: one key read through an outer variable, one through a
# fallback, and two that apply only while a third has a value.
_PROGRAM = """
var serviceKey = builder.Configuration["Services:ServiceKey"] ?? "";
var corsOrigins = builder.Configuration["CORS_ORIGINS"]?.Split(',') ?? new[] { "*" };
var unrelated = builder.Configuration["Unrelated:Key"];

if (app.Environment.IsProduction())
{
    var configErrors = new List<string>();

    // a comment naming unrelated
    if (string.IsNullOrEmpty(serviceKey) || serviceKey == "platform_internal_secret")
        configErrors.Add("Services:ServiceKey must be configured, unrelated to anything");

    if (corsOrigins.Contains("*"))
        configErrors.Add("CORS_ORIGINS must not contain '*' in production");

    var amiHost = builder.Configuration["Asterisk:Ami:Hostname"];
    if (!string.IsNullOrEmpty(amiHost))
    {
        var amiUser = builder.Configuration["Asterisk:Ami:Username"];
        var amiPass = builder.Configuration["Asterisk:Ami:Password"];
        if (string.IsNullOrEmpty(amiUser) || string.IsNullOrEmpty(amiPass))
            configErrors.Add($"required {string.Join(",", configErrors)}");
    }

    if (configErrors.Count > 0)
        throw new InvalidOperationException("Production configuration errors");
}
"""

# The production block after service-routes-stay-inside: the empty test stays inline, the policy judges the rest.
_PROGRAM_WITH_POLICY = """
var serviceKey = builder.Configuration["Services:ServiceKey"] ?? "";
var corsOrigins = builder.Configuration["CORS_ORIGINS"]?.Split(',') ?? new[] { "*" };

if (app.Environment.IsProduction())
{
    var configErrors = new List<string>();

    if (string.IsNullOrEmpty(serviceKey))
        configErrors.Add("Services:ServiceKey must be configured in production");
    else if (ServiceKeyPolicy.RefusalFor(serviceKey) is { } serviceKeyRefusal)
        configErrors.Add(serviceKeyRefusal);

    if (corsOrigins.Contains("*"))
        configErrors.Add("CORS_ORIGINS must not contain '*' in production");

    var amiHost = builder.Configuration["Asterisk:Ami:Hostname"];
    if (!string.IsNullOrEmpty(amiHost))
    {
        var amiUser = builder.Configuration["Asterisk:Ami:Username"];
        var amiPass = builder.Configuration["Asterisk:Ami:Password"];
        if (string.IsNullOrEmpty(amiUser) || string.IsNullOrEmpty(amiPass))
            configErrors.Add("required");
    }
}
"""


def _policy(shipped):
    entries = "".join(f'        "{k}",\n' for k in shipped)
    return ("namespace Verbara.Platform.Api;\n\ninternal static class ServiceKeyPolicy\n{\n"
            "    public const int MinimumBytes = 32;\n\n"
            "    public static readonly string[] ShippedKeys =\n    [\n" + entries + "    ];\n}\n")


_APPSETTINGS = '{ "Asterisk": { "Ami": { "Hostname": "localhost", "Port": 5038 } } }\n'

# The shape of the mail service's reply-mailbox check: a switch, settings required while it is on (one per mailbox,
# by index) and one that falls back to a setting required elsewhere.
_SWITCH_VALIDATOR = """
internal sealed class CsatReplyMailboxSettingsValidator : IValidateOptions<ImapPollerOptions>
{
    internal const string SwitchKey = "Imap:Enabled";

    public ValidateOptionsResult Validate(string? name, ImapPollerOptions options)
    {
        Require(failures, "CsatCapture:ApiBaseAddress", forward.ApiBaseAddress);
        RequireEither(failures, "CsatCapture:ServiceKey", "Services:ServiceKey", forward.ServiceKey);
        for (var i = 0; i < count; i++)
        {
            Require(failures, $"Imap:Mailboxes:{i}:Host", mailbox?.Host);
        }
    }

    private static void Require(List<string> failures, string key, string? value) { }
}
"""

_MAILBOX_LISTED = (
    "# Imap__Enabled=true\n"
    "# CsatCapture__ApiBaseAddress=http://platform-api:5000\n"
    "# Imap__Mailboxes__0__Host=\n"
)

_MAILBOX_ON = (
    "Imap__Enabled=true\n"
    "CsatCapture__ApiBaseAddress=http://platform-api:5000\n"
    "Imap__Mailboxes__0__Host=imap.example.test\n"
)

_COMPLETE = (
    "CORS_ORIGINS=https://your-domain.com\n"
    "Services__ServiceKey=\n"
    "Asterisk__Ami__Username=\n"
    "Asterisk__Ami__Password=\n"
)


def _service(name, dockerfile, env_file=".env.production", environment=None):
    text = f"  {name}:\n    build:\n      context: ..\n      dockerfile: {dockerfile}\n"
    if env_file:
        text += f"    env_file:\n      - {env_file}\n"
    if environment:
        text += "    environment:\n" + "".join(f"      - {line}\n" for line in environment)
    return text


_API = _service("platform-api", "Dockerfile", environment=["ASPNETCORE_ENVIRONMENT=Production"])
_MAIL_SVC = _service("mail", "src/Verbara.Platform.Mail/Dockerfile.mail")


class CheckEnvExampleStartupSettingsTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self._tmp.cleanup)
        self.root = self._tmp.name
        self._write("src/Verbara.Platform.Api/Program.cs", _PROGRAM)
        self._write("src/Verbara.Platform.Api/appsettings.json", _APPSETTINGS)

    def _write(self, rel, text):
        path = os.path.join(self.root, rel)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(text)

    def _stack(self, services, example=_COMPLETE, rel="docker/docker-compose.production.yml"):
        self._write(rel, "services:\n" + services)
        if example is not None:
            self._write("docker/.env.production.example", example)

    def _run(self, root=None):
        return subprocess.run([sys.executable, _SCRIPT, "--root", root or self.root],
                              capture_output=True, text=True, check=False)

    def _drop(self, key):
        return "".join(line + "\n" for line in _COMPLETE.splitlines() if not line.startswith(key + "="))

    def test_passes_when_the_example_lists_every_setting(self):
        self._stack(_API + _MAIL_SVC)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for key in ("Services__ServiceKey", "CORS_ORIGINS", "Asterisk__Ami__Username", "Asterisk__Ami__Password"):
            self.assertIn(key, r.stdout)
        self.assertIn("docker/docker-compose.production.yml:platform-api", r.stdout)
        self.assertIn("docker/docker-compose.production.yml:mail", r.stdout)

    def test_fails_for_each_api_setting_the_example_lacks(self):
        for key in ("Services__ServiceKey", "CORS_ORIGINS", "Asterisk__Ami__Username", "Asterisk__Ami__Password"):
            with self.subTest(key=key):
                self._stack(_API + _MAIL_SVC, example=self._drop(key))
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"platform-api refuses to start without {key}", r.stdout)
                self.assertIn("docker/.env.production.example has no", r.stdout)
                self.assertIn("src/Verbara.Platform.Api/Program.cs:", r.stdout)

    def test_a_secret_the_mail_service_reads_at_first_use_is_not_required_at_start(self):
        # The reply-token signer is built the first time a reply is checked (#690), so only the reply-mailbox switch
        # makes its secret a start-up setting; building it from a field read at first use is no start-up refusal.
        self._write("src/Verbara.Platform.Mail/ServiceCollectionExtensions.cs",
                    'services.Configure<ImapPollerOptions>(configuration.GetSection("Imap"));\n'
                    "services.AddSingleton<ICsatReplyTokenSigner, DeferredCsatReplyTokenSigner>();\n")
        self._write("src/Verbara.Platform.Mail/Services/DeferredCsatReplyTokenSigner.cs",
                    "return new HmacCsatReplyTokenSigner(options.TokenSigningSecret, options.TokenTtl);\n")
        self._stack(_API + _MAIL_SVC)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("Imap__TokenSigningSecret", r.stdout)

    def test_a_key_in_the_service_environment_counts(self):
        api = _service("platform-api", "Dockerfile",
                       environment=["ASPNETCORE_ENVIRONMENT=Production", "Services__ServiceKey=${SERVICE_KEY:?set}"])
        self._stack(api + _MAIL_SVC, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_keys_are_matched_without_case(self):
        self._stack(_API + _MAIL_SVC, example=_COMPLETE.replace("Services__ServiceKey", "SERVICES__SERVICEKEY"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_ami_pair_is_not_required_when_the_hostname_is_cleared(self):
        example = self._drop("Asterisk__Ami__Username").replace("Asterisk__Ami__Password=\n", "")
        self._stack(_API + _MAIL_SVC, example=example + "Asterisk__Ami__Hostname=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_ami_pair_is_required_when_appsettings_sets_the_hostname(self):
        self._stack(_API + _MAIL_SVC, example=self._drop("Asterisk__Ami__Username"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("while Asterisk__Ami__Hostname is set", r.stdout)

    def test_the_ami_pair_is_not_required_when_no_hostname_is_configured(self):
        self._write("src/Verbara.Platform.Api/appsettings.json", '{ "Asterisk": { "Ami": { "Port": 5038 } } }\n')
        self._stack(_API + _MAIL_SVC, example=self._drop("Asterisk__Ami__Username"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_hostname_itself_and_unrelated_keys_are_not_required(self):
        self._stack(_API + _MAIL_SVC)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("Unrelated__Key", r.stdout)
        self.assertNotIn("Asterisk__Ami__Hostname,", r.stdout)

    def test_the_production_check_is_skipped_outside_production(self):
        api = _service("platform-api", "Dockerfile", environment=["ASPNETCORE_ENVIRONMENT=Development"])
        self._stack(api + _MAIL_SVC, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_unset_environment_is_production(self):
        api = _service("platform-api", "Dockerfile")
        self._stack(api + _MAIL_SVC, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)

    def test_an_api_image_is_recognised(self):
        api = ("  platform-api:\n    image: ghcr.io/verbara/platform/api:v2.40.0\n"
               "    env_file: .env.production\n")
        self._stack(api, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start without Services__ServiceKey", r.stdout)

    def test_a_mail_image_is_recognised(self):
        mail = "  mail:\n    image: ghcr.io/verbara/platform/mail:v2.40.0\n    env_file: [.env.production]\n"
        self._with_validator()
        self._stack(_API + mail)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("mail reads Imap__Enabled", r.stdout)

    def test_a_stack_without_env_file_that_sets_only_the_service_key_fails_for_the_defaults_the_api_refuses(self):
        # docker/docker-compose.verified.yml of v2.45.0: CORS_ORIGINS falls back to `*` in Program.cs and the AMI host
        # comes from appsettings.json with no credentials, so the Api refuses its own defaults for both.
        api = _service("platform-api", "Dockerfile", env_file=None,
                       environment=["ASPNETCORE_ENVIRONMENT=Production", "Services__ServiceKey=${SERVICE_KEY:?set it}"])
        self._stack(api + _MAIL_SVC, example=_COMPLETE)
        self._write("docker/.env.production.example", _COMPLETE.replace("Services__ServiceKey=", "SERVICE_KEY="))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        for key in ("CORS_ORIGINS", "Asterisk__Ami__Username", "Asterisk__Ami__Password"):
            self.assertIn(f"docker/docker-compose.production.yml: platform-api refuses to start without {key}", r.stdout)
        self.assertNotIn("without Services__ServiceKey", r.stdout)

    def test_a_stack_without_env_file_that_never_sets_the_service_key_fails(self):
        # docker/docker-compose.verified.yml before it set one: the Api, in Production, stops at start.
        api = _service("platform-api", "Dockerfile", env_file=None, environment=["ASPNETCORE_ENVIRONMENT=Production"])
        self._stack(api + _MAIL_SVC, example=_COMPLETE)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.production.yml: platform-api refuses to start without "
                      "Services__ServiceKey", r.stdout)
        self.assertIn("does not set it", r.stdout)

    def test_a_published_api_image_without_any_environment_fails_in_production(self):
        self._write("docker/docker-compose.verified.yml",
                    "services:\n  platform-api:\n    image: ghcr.io/verbara/platform/api@sha256:abc\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.verified.yml: platform-api refuses to start without Services__ServiceKey",
                      r.stdout)
        self.assertIn(".env.<name>.example next to docker/docker-compose.verified.yml", r.stdout)

    def test_a_stack_without_env_file_outside_production_is_left_to_its_defaults(self):
        api = _service("platform-api", "Dockerfile", env_file=None, environment=["ASPNETCORE_ENVIRONMENT=Development"])
        self._stack(api + _MAIL_SVC, example=_COMPLETE)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("production.yml:platform-api", r.stdout)

    def test_a_service_key_in_appsettings_counts_for_a_stack_that_does_not_set_it(self):
        self._write("src/Verbara.Platform.Api/appsettings.json",
                    '{ "Services": { "ServiceKey": "from-appsettings" }, "Asterisk": { "Ami": { "Hostname": "" } } }\n')
        api = _service("platform-api", "Dockerfile", env_file=None, environment=["ASPNETCORE_ENVIRONMENT=Production"])
        self._stack(api + _MAIL_SVC, example=_COMPLETE)
        r = self._run()
        self.assertNotIn("refuses to start without Services__ServiceKey", r.stdout)

    def test_an_overlay_service_is_left_to_its_base(self):
        overlay = "  platform-api:\n    env_file: .env.production\n"
        self._stack(overlay + _MAIL_SVC, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_fails_when_neither_the_env_file_nor_its_example_is_in_the_tree(self):
        self._stack(_API + _MAIL_SVC, example=None)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/.env.production, which is not in the tree", r.stdout)

    def test_the_operators_own_file_wins_over_the_example(self):
        self._stack(_API + _MAIL_SVC, example=self._drop("Services__ServiceKey"))
        self._write("docker/.env.production", _COMPLETE)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_reset_build_in_an_overlay_falls_back_to_the_image(self):
        api = ("  platform-api:\n    build: !reset []\n    image: ghcr.io/verbara/platform/api:v2.40.0\n"
               "    env_file: .env.production\n")
        self._stack(api, example=self._drop("Services__ServiceKey"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)

    def test_exits_2_when_the_production_block_is_gone(self):
        self._write("src/Verbara.Platform.Api/Program.cs", "var x = 1;\n")
        self._stack(_API + _MAIL_SVC)
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("IsProduction", r.stderr)

    def test_exits_2_when_no_service_reads_an_env_file(self):
        api = _service("platform-api", "Dockerfile", env_file=None, environment=["ASPNETCORE_ENVIRONMENT=Development"])
        self._stack(api)
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def _with_validator(self):
        self._write("src/Verbara.Platform.Mail/Services/CsatReplyMailboxSettingsValidator.cs", _SWITCH_VALIDATOR)

    def test_passes_when_the_mailbox_settings_are_listed_commented_next_to_the_switch(self):
        self._with_validator()
        self._stack(_API + _MAIL_SVC, example=_COMPLETE + _MAILBOX_LISTED)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("CsatCapture__ApiBaseAddress (while Imap__Enabled is true)", r.stdout)
        self.assertIn("Imap__Mailboxes__0__Host (while Imap__Enabled is true)", r.stdout)

    def test_fails_for_each_mailbox_setting_the_example_lacks(self):
        self._with_validator()
        for key in ("CsatCapture__ApiBaseAddress", "Imap__Mailboxes__0__Host"):
            with self.subTest(key=key):
                listed = "".join(line + "\n" for line in _MAILBOX_LISTED.splitlines() if key + "=" not in line)
                self._stack(_API + _MAIL_SVC, example=_COMPLETE + listed)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"mail needs {key} while Imap__Enabled is true", r.stdout)
                self.assertIn("src/Verbara.Platform.Mail/Services/CsatReplyMailboxSettingsValidator.cs:", r.stdout)
                self.assertIn(f"add # {key}= next to Imap__Enabled", r.stdout)

    def test_fails_when_the_example_does_not_mention_the_switch(self):
        self._with_validator()
        listed = "".join(line + "\n" for line in _MAILBOX_LISTED.splitlines() if "Imap__Enabled" not in line)
        self._stack(_API + _MAIL_SVC, example=_COMPLETE + listed)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("has no Imap__Enabled line", r.stdout)

    def test_fails_when_the_switch_is_on_and_a_setting_is_only_commented(self):
        self._with_validator()
        example = _COMPLETE + _MAILBOX_LISTED.replace("# Imap__Enabled=true", "Imap__Enabled=true")
        self._stack(_API + _MAIL_SVC, example=example)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("mail needs CsatCapture__ApiBaseAddress while Imap__Enabled is true", r.stdout)
        self.assertIn("sets Imap__Enabled=true", r.stdout)

    def test_passes_when_the_switch_is_on_and_every_setting_is_set(self):
        self._with_validator()
        example = _COMPLETE + _MAILBOX_ON
        self._stack(_API + _MAIL_SVC, example=example)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_fails_when_the_switch_is_on_and_a_setting_is_empty(self):
        # The service refuses an empty value as it refuses a missing one, so `Key=` with the switch on fails too.
        self._with_validator()
        example = _COMPLETE + _MAILBOX_ON.replace("__Host=imap.example.test", "__Host=")
        self._stack(_API + _MAIL_SVC, example=example)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("mail needs Imap__Mailboxes__0__Host while Imap__Enabled is true", r.stdout)
        self.assertIn("give Imap__Mailboxes__0__Host a value", r.stdout)
        self.assertNotIn("CsatCapture__ApiBaseAddress while", r.stdout)

    def test_fails_when_the_switch_is_on_and_a_setting_interpolates_to_empty(self):
        self._with_validator()
        mail = _service("mail", "src/Verbara.Platform.Mail/Dockerfile.mail",
                        environment=["Imap__Enabled=true", "CsatCapture__ApiBaseAddress=http://platform-api:5000",
                                     "Imap__Mailboxes__0__Host=${IMAP_HOST:-}"])
        self._stack(_API + mail)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("give Imap__Mailboxes__0__Host a value", r.stdout)

    def test_an_empty_setting_is_fine_while_the_switch_is_off(self):
        self._with_validator()
        mail = _service("mail", "src/Verbara.Platform.Mail/Dockerfile.mail",
                        environment=["Imap__Enabled=${IMAP_ENABLED:-false}", "CsatCapture__ApiBaseAddress=",
                                     "Imap__Mailboxes__0__Host=${IMAP_HOST:-}"])
        self._stack(_API + mail)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_switch_set_to_false_needs_the_settings_listed_only(self):
        self._with_validator()
        example = _COMPLETE + _MAILBOX_LISTED.replace("# Imap__Enabled=true", "Imap__Enabled=false")
        self._stack(_API + _MAIL_SVC, example=example)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_setting_with_a_fallback_is_not_required(self):
        self._with_validator()
        self._stack(_API + _MAIL_SVC, example=_COMPLETE + _MAILBOX_LISTED)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("CsatCapture__ServiceKey", r.stdout)

    def test_the_service_environment_counts_for_the_switch_and_its_settings(self):
        self._with_validator()
        mail = _service("mail", "src/Verbara.Platform.Mail/Dockerfile.mail",
                        environment=["Imap__Enabled=true", "CsatCapture__ApiBaseAddress=http://platform-api:5000",
                                     "Imap__Mailboxes__0__Host=imap.example.test"])
        self._stack(_API + mail)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_exits_2_when_a_file_requires_settings_without_naming_its_switch(self):
        self._write("src/Verbara.Platform.Mail/Services/CsatReplyMailboxSettingsValidator.cs",
                    _SWITCH_VALIDATOR.replace('internal const string SwitchKey = "Imap:Enabled";', ""))
        self._stack(_API + _MAIL_SVC, example=_COMPLETE + _MAILBOX_LISTED)
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)
        self.assertIn("SwitchKey", r.stderr)

    # A stack that passes its settings inline (#689): docker/docker-compose.full.yml sets Services__ServiceKey from
    # ${SERVICE_KEY:-<the default the Api refuses>}, and an operator copies docker/.env.full.example to run it.
    def _inline(self, environment, example=None, rel="docker/docker-compose.full.yml",
                example_rel="docker/.env.full.example", leave_out=()):
        if not any(e.startswith("Services__ServiceKey") for e in environment):
            # A value every version of the check takes, so the case's own setting is the only one in question.
            environment = environment + ["Services__ServiceKey=" + "0123456789abcdef" * 4]
        # The Api refuses its own defaults for these two, so a case that is not about them gives them a value it takes.
        if not any(e.startswith("CORS_ORIGINS") for e in environment) and "CORS_ORIGINS" not in leave_out:
            environment = environment + ["CORS_ORIGINS=https://console.example.test"]
        if not any(e.startswith("Asterisk__Ami__Hostname") for e in environment) and "Asterisk__Ami__Hostname" not in leave_out:
            environment = environment + ["Asterisk__Ami__Hostname="]
        api = _service("platform-api", "Dockerfile", env_file=None,
                       environment=["ASPNETCORE_ENVIRONMENT=Production"] + environment)
        self._write(rel, "services:\n" + api)
        if example is not None:
            self._write(example_rel, example)

    def test_an_inline_default_the_api_refuses_fails(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-platform_internal_secret}"], example="POSTGRES_PASSWORD=x\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.full.yml: platform-api refuses to start with Services__ServiceKey at the "
                      "built-in default", r.stdout)
        self.assertIn("from docker/.env.full.example", r.stdout)
        self.assertIn("${SERVICE_KEY:?...}", r.stdout)
        self.assertNotIn("platform_internal_secret", r.stdout)

    def test_an_inline_default_fails_when_the_example_leaves_its_variable_empty(self):
        # `${VAR:-default}` falls back on an empty value too, so an empty `VAR=` in the example still starts the
        # service with the refused default.
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-platform_internal_secret}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("at the built-in default", r.stdout)

    def test_an_inline_default_passes_when_the_example_sets_another_value(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-platform_internal_secret}"],
                     example="SERVICE_KEY=generated-by-the-operator\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_literal_default_fails(self):
        self._inline(["Services__ServiceKey=platform_internal_secret"])
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("at the built-in default", r.stdout)

    def test_the_refused_default_is_read_from_the_code(self):
        self._write("src/Verbara.Platform.Api/Program.cs", _PROGRAM.replace('"platform_internal_secret"', '"other"'))
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-platform_internal_secret}"])
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_required_variable_passes_when_the_example_lists_it(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?set SERVICE_KEY}"], example="# a comment\nSERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.full.yml:platform-api", r.stdout)

    def test_an_inline_required_variable_fails_when_the_example_lacks_it(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?set SERVICE_KEY}"], example="POSTGRES_PASSWORD=x\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("compose refuses to start without SERVICE_KEY, and docker/.env.full.example has no SERVICE_KEY "
                      "line", r.stdout)

    def test_an_inline_required_variable_fails_without_an_example(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?set SERVICE_KEY}"])
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("no .env example next to docker/docker-compose.full.yml", r.stdout)

    def test_the_example_is_found_by_the_stack_name(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?set}"], example="SERVICE_KEY=\n",
                     rel="docker/docker-compose.demo.yml", example_rel="docker/.env.full.example")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self._write("docker/.env.demo.example", "SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_empty_value_fails_unless_the_example_lists_its_variable(self):
        # CORS_ORIGINS is read by the production check but not refused empty, so a listed variable is the operator's.
        self._inline(["CORS_ORIGINS=${CORS_ORIGINS:-}"], example="POSTGRES_PASSWORD=x\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("has no CORS_ORIGINS line", r.stdout)
        self._write("docker/.env.full.example", "CORS_ORIGINS=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_key_refused_empty_fails_when_the_example_leaves_its_variable_empty(self):
        # The example copied unchanged starts the Api with an empty service key, which the production check refuses,
        # unless compose itself refuses to start without the variable (`${VAR:?...}`). `${VAR?...}` does not: it
        # refuses only an unset variable, and the example sets it, empty.
        for raw in ("${SERVICE_KEY:-}", "${SERVICE_KEY}", "$SERVICE_KEY", "${SERVICE_KEY-platform_internal_secret}",
                    "${SERVICE_KEY?set SERVICE_KEY}"):
            with self.subTest(raw=raw):
                self._inline(["Services__ServiceKey=" + raw], example="# the service key\nSERVICE_KEY=\n")
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("platform-api refuses to start with Services__ServiceKey empty", r.stdout)
                self.assertIn("docker/.env.full.example leaves SERVICE_KEY empty", r.stdout)
                self.assertIn("${SERVICE_KEY:?...}", r.stdout)

    def test_an_inline_key_refused_empty_passes_when_compose_refuses_the_empty_variable(self):
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?set SERVICE_KEY}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_key_checked_only_when_set_is_not_refused_empty(self):
        # `!string.IsNullOrEmpty(x) && ...` checks x only while it has a value, so an empty x starts the service.
        program = _PROGRAM.replace(
            "    if (corsOrigins.Contains(\"*\"))",
            "    var prefix = builder.Configuration[\"Routing:Prefix\"];\n"
            "    if (!string.IsNullOrEmpty(prefix) && prefix.Length > 8)\n"
            "        configErrors.Add(\"Routing:Prefix too long\");\n\n"
            "    if (corsOrigins.Contains(\"*\"))")
        self.assertNotEqual(program, _PROGRAM)
        self._write("src/Verbara.Platform.Api/Program.cs", program)
        self._inline(["Routing__Prefix=${ROUTING_PREFIX:-}"], example="ROUTING_PREFIX=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("Routing__Prefix", r.stdout)

    def test_an_inline_ami_password_refused_empty_fails_when_the_example_leaves_it_empty(self):
        self._inline(["Asterisk__Ami__Hostname=asterisk", "Asterisk__Ami__Username=platform",
                      "Asterisk__Ami__Password=${AMI_PASSWORD:-}"], example="AMI_PASSWORD=\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("refuses to start with Asterisk__Ami__Password empty", r.stdout)
        self._inline(["Asterisk__Ami__Hostname=asterisk", "Asterisk__Ami__Username=platform",
                      "Asterisk__Ami__Password=${AMI_PASSWORD:-}"], example="AMI_PASSWORD=set-by-the-operator\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_inline_settings_outside_production_are_not_checked(self):
        api = _service("platform-api", "Dockerfile", env_file=None,
                       environment=["ASPNETCORE_ENVIRONMENT=Development",
                                    "Services__ServiceKey=${SERVICE_KEY:-platform_internal_secret}"])
        self._write("docker/docker-compose.full.yml", "services:\n" + api)
        r = self._run()
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)

    def test_an_inline_ami_pair_is_checked_while_its_hostname_is_set(self):
        self._inline(["Asterisk__Ami__Hostname=asterisk", "Asterisk__Ami__Password=${AMI_PASSWORD:-}"],
                     example="POSTGRES_PASSWORD=x\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("refuses to start without Asterisk__Ami__Password", r.stdout)
        self._inline(["Asterisk__Ami__Hostname=", "Asterisk__Ami__Password=${AMI_PASSWORD:-}"],
                     example="POSTGRES_PASSWORD=x\n")
        r = self._run()
        # The AMI pair is not checked, with no hostname.
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("refuses to start without Asterisk__Ami__Password", r.stdout)

    # A setting the file leaves out, whose own default the Api refuses (the-verified-stack-starts-as-shipped).
    def test_an_inline_stack_that_leaves_out_a_key_whose_code_default_is_refused_fails(self):
        self._inline([], leave_out=("CORS_ORIGINS",))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.full.yml: platform-api refuses to start without CORS_ORIGINS", r.stdout)
        self.assertIn("src/Verbara.Platform.Api/Program.cs:3", r.stdout)
        self.assertNotIn("Asterisk__Ami", r.stdout)

    def test_the_refused_code_default_is_read_from_the_code(self):
        # The same file passes when the code falls back to a value the production block takes, and when the block
        # refuses another value than the fallback.
        for old, new in (('new[] { "*" }', 'new[] { "https://default.example.test" }'),
                         ('corsOrigins.Contains("*")', 'corsOrigins.Contains("http://insecure")')):
            with self.subTest(new=new):
                self.assertIn(old, _PROGRAM)
                self._write("src/Verbara.Platform.Api/Program.cs", _PROGRAM.replace(old, new))
                self._inline([], leave_out=("CORS_ORIGINS",))
                r = self._run()
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_refused_code_default_passes_when_appsettings_sets_the_key(self):
        self._write("src/Verbara.Platform.Api/appsettings.json", '{ "CORS_ORIGINS": "https://console.example.test" }\n')
        self._inline([], leave_out=("CORS_ORIGINS",))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_appsettings_value_the_check_refuses_fails_like_the_code_default(self):
        self._write("src/Verbara.Platform.Api/appsettings.json", '{ "CORS_ORIGINS": "*" }\n')
        self._inline([], leave_out=("CORS_ORIGINS",))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start without CORS_ORIGINS", r.stdout)

    def test_an_inline_stack_may_leave_the_pair_out_when_appsettings_sets_it(self):
        self._write("src/Verbara.Platform.Api/appsettings.json",
                    '{ "Asterisk": { "Ami": { "Hostname": "localhost", "Username": "u", "Password": "p" } } }\n')
        self._inline([], leave_out=("Asterisk__Ami__Hostname",))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_value_that_contains_a_refused_item_fails(self):
        for raw in ("*", "${CORS_ORIGINS:-*}", "https://console.example.test,*"):
            with self.subTest(raw=raw):
                self._inline(["CORS_ORIGINS=" + raw], example="CORS_ORIGINS=\n")
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("platform-api refuses to start with CORS_ORIGINS", r.stdout)
                self.assertNotIn("openssl", r.stdout)

    def test_an_inline_value_that_holds_the_refused_text_inside_an_item_passes(self):
        # Program.cs splits the value, so `Contains("*")` compares whole origins.
        self._inline(["CORS_ORIGINS=https://*.example.test"])
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_env_file_branch_a_value_that_contains_a_refused_item_fails(self):
        self._stack(_API, example=_COMPLETE.replace("CORS_ORIGINS=https://your-domain.com", "CORS_ORIGINS=*"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start with CORS_ORIGINS", r.stdout)
        self.assertIn("docker/.env.production.example", r.stdout)
        self.assertNotIn("openssl", r.stdout)

    def test_an_inline_stack_that_leaves_out_the_pair_appsettings_makes_necessary_fails(self):
        self._inline([], leave_out=("Asterisk__Ami__Hostname",))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        for key in ("Asterisk__Ami__Username", "Asterisk__Ami__Password"):
            self.assertIn(f"platform-api refuses to start without {key} while Asterisk__Ami__Hostname is set", r.stdout)
        # Both ways out: the pair, or an empty host.
        self.assertIn("or set Asterisk__Ami__Hostname empty", r.stdout)
        self.assertNotIn("CORS_ORIGINS", r.stdout)

    def test_an_inline_stack_may_leave_the_pair_out_when_no_host_is_configured(self):
        self._write("src/Verbara.Platform.Api/appsettings.json", '{ "Asterisk": { "Ami": { "Port": 5038 } } }\n')
        self._inline([], leave_out=("Asterisk__Ami__Hostname",))
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_host_without_its_pair_fails(self):
        self._inline(["Asterisk__Ami__Hostname=asterisk"])
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("refuses to start without Asterisk__Ami__Username", r.stdout)

    def test_an_inline_empty_host_passes(self):
        self._inline(["Asterisk__Ami__Hostname="])
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    _HOST = "Asterisk__Ami__Hostname=${AMI_HOST?set AMI_HOST, empty for no telephony}"

    def test_a_host_from_a_variable_needs_its_pair_from_listed_variables(self):
        # The example starts with an empty host, so the file starts as copied; the operator who fills the host must
        # find where to put the credentials.
        pair = ["Asterisk__Ami__Username=${AMI_USER:-}", "Asterisk__Ami__Password=${AMI_PASSWORD:-}"]
        for case, environment, example, missing in (
                ("the pair is left out", [], "AMI_HOST=\n", "Asterisk__Ami__Username"),
                ("the example lacks a variable", pair, "AMI_HOST=\nAMI_USER=\n", "Asterisk__Ami__Password"),
                ("a fixed value", [pair[0], "Asterisk__Ami__Password=fixed"], "AMI_HOST=\nAMI_USER=\n",
                 "Asterisk__Ami__Password")):
            with self.subTest(case=case):
                self._inline([self._HOST] + environment, example=example)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(missing, r.stdout)
                self.assertIn("AMI_HOST", r.stdout)
        self._inline([self._HOST] + pair, example="AMI_HOST=\nAMI_USER=\nAMI_PASSWORD=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_a_host_from_a_required_variable_the_example_lacks_fails(self):
        self._inline([self._HOST, "Asterisk__Ami__Username=${AMI_USER:-}", "Asterisk__Ami__Password=${AMI_PASSWORD:-}"],
                     example="AMI_USER=\nAMI_PASSWORD=\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("compose refuses to start without AMI_HOST, and docker/.env.full.example has no AMI_HOST line",
                      r.stdout)

    def test_an_inline_overlay_is_left_to_its_base(self):
        # Neither `build:` nor `image:`: the base file carries the settings.
        self._inline([])
        self._write("docker/docker-compose.overlay.yml",
                    "services:\n  platform-api:\n    environment:\n      - ASPNETCORE_ENVIRONMENT=Production\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertNotIn("overlay", r.stdout)

    # Forms the check used to let through (review of the-verified-stack-starts-as-shipped, P3-1, P3-2 and P3-4).
    def _only(self, service, rel="docker/docker-compose.verified.yml"):
        self._write(rel, "services:\n  platform-api:\n" + service)

    def test_an_image_from_a_variable_is_recognised_by_its_default(self):
        self._only("    image: ${API_IMAGE:-ghcr.io/verbara/platform/api}\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start without CORS_ORIGINS", r.stdout)

    def test_an_image_nothing_names_fails_when_the_service_sets_an_api_setting(self):
        self._inline([])  # a stack the check does read, so the run has something to check
        for image in ("${API_IMAGE}", "${API_IMAGE:?set it}"):
            with self.subTest(image=image):
                self._only(f'    image: "{image}"\n    environment:\n      Services__ServiceKey: ${{K:?set}}\n')
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("docker/docker-compose.verified.yml: platform-api sets Services__ServiceKey, and its "
                              "image", r.stdout)
        self._only('    image: "${API_IMAGE:?set it}"\n    environment:\n      Asterisk__Ami__Hostname: ""\n')
        r = self._run()  # the smoke override: it sets no such setting, and its base is checked
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_extended_service_is_read_with_its_base(self):
        base = ("services:\n  base:\n    image: ghcr.io/verbara/platform/api:v1\n    environment:\n"
                "      Services__ServiceKey: " + "k" * 40 + "\n      Asterisk__Ami__Hostname: \"\"\n")
        self._write("docker/base.yaml.txt", base)
        self._only("    extends: {file: base.yaml.txt, service: base}\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start without CORS_ORIGINS", r.stdout)
        self.assertNotIn("Services__ServiceKey", r.stdout)
        self._only("    extends: {file: base.yaml.txt, service: base}\n"
                   "    environment: [\"CORS_ORIGINS=https://console.example.test\"]\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        for ref in ("{file: base.yaml.txt, service: gone}", "platform-api"):
            with self.subTest(ref=ref):
                self._only(f"    extends: {ref}\n")
                self.assertEqual(self._run().returncode, 2)

    def test_an_overlay_value_the_api_refuses_fails(self):
        self._with_policy()
        self._inline([])
        for line, text in (("CORS_ORIGINS=*", "CORS_ORIGINS containing '*'"),
                           ("CORS_ORIGINS=${CORS_ORIGINS:-*}", "CORS_ORIGINS containing '*'"),
                           ("Services__ServiceKey=short", "Services__ServiceKey shorter than 32 bytes"),
                           ("Services__ServiceKey=", "Services__ServiceKey empty")):
            with self.subTest(line=line):
                self._write("docker/docker-compose.overlay.yml",
                            f"services:\n  platform-api:\n    environment:\n      - {line}\n")
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"docker/docker-compose.overlay.yml: platform-api refuses to start with {text}", r.stdout)
        for lines in (["CORS_ORIGINS=https://console.example.test"], ["Services__ServiceKey=${SERVICE_KEY}"],
                      ["ASPNETCORE_ENVIRONMENT=Development", "CORS_ORIGINS=*"]):
            with self.subTest(lines=lines):
                self._write("docker/docker-compose.overlay.yml", "services:\n  platform-api:\n    environment:\n"
                            + "".join(f"      - {line}\n" for line in lines))
                r = self._run()
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_inline_key_passed_through_from_the_shell_is_not_a_value(self):
        # `KEY` alone: compose does not stop when the shell has no KEY, and the Api starts on the default it refuses.
        for key in ("CORS_ORIGINS", "Services__ServiceKey"):
            with self.subTest(key=key):
                self._inline([key])
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"platform-api refuses to start without {key}", r.stdout)
                self.assertIn("${VAR:?...}", r.stdout)

    def test_production_is_matched_without_case(self):
        # IHostEnvironment.IsProduction() ignores the case.
        api = _service("platform-api", "Dockerfile", env_file=None, environment=["ASPNETCORE_ENVIRONMENT=production"])
        self._stack(api)
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        api = _service("platform-api", "Dockerfile", environment=["ASPNETCORE_ENVIRONMENT=production"])
        self._stack(api, example=self._drop("CORS_ORIGINS"))
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)

    def test_env_file_branch_an_inline_empty_value_hides_the_operators(self):
        example = _COMPLETE + "Asterisk__Ami__Hostname=pbx\n"
        for key in ("Asterisk__Ami__Username", "Services__ServiceKey"):
            with self.subTest(key=key):
                self._stack(_service("platform-api", "Dockerfile", environment=[key + "="]), example=example)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(f"platform-api refuses to start with {key} empty", r.stdout)
        self._stack(_service("platform-api", "Dockerfile", environment=["Asterisk__Ami__Hostname=",
                                                                     "Asterisk__Ami__Username="]), example=example)
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_values_refused_together_fail_together_only(self):
        program = _PROGRAM.replace(
            '            configErrors.Add($"required {string.Join(",", configErrors)}");\n',
            '            configErrors.Add($"required {string.Join(",", configErrors)}");\n'
            '        else if (string.Equals(amiUser, "admin", StringComparison.Ordinal)\n'
            '                 && string.Equals(amiPass, "admin", StringComparison.Ordinal))\n'
            '            configErrors.Add("development credentials");\n')
        self.assertNotEqual(program, _PROGRAM)
        self._write("src/Verbara.Platform.Api/Program.cs", program)
        for host, user, password, want in (("pbx", "admin", "admin", 1), ("pbx", "admin", "other", 0),
                                           ("pbx", "other", "admin", 0), ("", "admin", "admin", 0)):
            settings = [f"Asterisk__Ami__Hostname={host}", f"Asterisk__Ami__Username={user}",
                        f"Asterisk__Ami__Password={password}"]
            with self.subTest(settings=settings, branch="inline"):
                self._inline(settings)
                r = self._run()
                self.assertEqual(r.returncode, want, r.stdout + r.stderr)
                if want:
                    self.assertIn("with Asterisk__Ami__Username and Asterisk__Ami__Password at the values", r.stdout)
            os.remove(os.path.join(self.root, "docker/docker-compose.full.yml"))
            with self.subTest(settings=settings, branch="env_file"):
                example = _COMPLETE.split("Asterisk__")[0] + "\n".join(settings) + "\n"
                self._stack(_API, example=example)
                r = self._run()
                self.assertEqual(r.returncode, want, r.stdout + r.stderr)
            os.remove(os.path.join(self.root, "docker/docker-compose.production.yml"))

    def test_the_repository_reads_the_values_refused_together(self):
        spec = importlib.util.spec_from_file_location("check_env_example_startup_settings", _SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        found = [r.refused_together for r in module.api_production_requirements(_REPO) if r.refused_together]
        self.assertEqual(found, [[{"Asterisk:Ami:Username": "admin", "Asterisk:Ami:Password": "admin"}]])

    # The service-key policy (service-routes-stay-inside): Program.cs keeps the empty test inline and asks
    # ServiceKeyPolicy for the rest, a key shorter than MinimumBytes of UTF-8 or one of ShippedKeys.
    def _with_policy(self, shipped=("platform_internal_secret", "r55-staging-service-key-change-in-prod",
                                    "demo-service-key-2026"), program=None):
        self._write("src/Verbara.Platform.Api/Program.cs", program or _PROGRAM_WITH_POLICY)
        self._write("src/Verbara.Platform.Api/ServiceKeyPolicy.cs", _policy(shipped))

    def test_an_inline_short_key_fails_in_production(self):
        self._with_policy()
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-a-key-of-thirty-one-bytes-xxxxx}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start with Services__ServiceKey shorter than 32 bytes", r.stdout)
        self.assertNotIn("a-key-of-thirty-one-bytes-xxxxx", r.stdout)

    def test_an_inline_shipped_key_fails_in_production(self):
        self._with_policy()
        for raw in ("demo-service-key-2026", "${SERVICE_KEY:-r55-staging-service-key-change-in-prod}"):
            with self.subTest(raw=raw):
                self._inline(["Services__ServiceKey=" + raw], example="SERVICE_KEY=\n")
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("platform-api refuses to start with Services__ServiceKey set to a key this repository "
                              "has shipped", r.stdout)
                self.assertNotIn("service-key", r.stdout.replace("Services__ServiceKey", ""))

    def test_an_inline_generated_key_passes_with_the_policy(self):
        self._with_policy()
        self._inline(["Services__ServiceKey=${SERVICE_KEY:?run openssl rand -hex 32}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_mutation_an_emptied_shipped_list_lets_a_long_shipped_key_pass(self):
        # The shipped case is caught by ShippedKeys, read from the policy file, not by the length rule: the Helm
        # chart's former default is 38 bytes.
        self._with_policy(shipped=())
        self._inline(["Services__ServiceKey=r55-staging-service-key-change-in-prod"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_an_empty_key_still_fails_with_the_policy_block(self):
        self._with_policy()
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
        self.assertIn("platform-api refuses to start with Services__ServiceKey empty", r.stdout)

    def test_mutation_removing_the_inline_empty_test_lets_an_empty_key_pass(self):
        program = _PROGRAM_WITH_POLICY.replace(
            "    if (string.IsNullOrEmpty(serviceKey))\n"
            "        configErrors.Add(\"Services:ServiceKey must be configured in production\");\n"
            "    else if",
            "    if")
        self.assertNotEqual(program, _PROGRAM_WITH_POLICY)
        self._with_policy(program=program)
        self._inline(["Services__ServiceKey=${SERVICE_KEY:-}"], example="SERVICE_KEY=\n")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def _env_file_stack(self, environment=None, env_value=""):
        api = _service("platform-api", "Dockerfile",
                       environment=["ASPNETCORE_ENVIRONMENT=Production"] + (environment or []))
        example = _COMPLETE.replace("Services__ServiceKey=\n", f"Services__ServiceKey={env_value}\n")
        self.assertIn(f"Services__ServiceKey={env_value}\n", example)
        self._stack(api, example=example)

    def test_env_file_branch_an_inline_override_that_is_short_or_shipped_fails(self):
        self._with_policy()
        for raw, refusal in (("a-key-of-thirty-one-bytes-xxxxx", "shorter than 32 bytes"),
                             ("${SERVICE_KEY:-demo-service-key-2026}", "a key this repository has shipped")):
            with self.subTest(raw=raw):
                self._env_file_stack(environment=["Services__ServiceKey=" + raw])
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn("docker/docker-compose.production.yml: platform-api refuses to start with "
                              f"Services__ServiceKey {'set to ' if 'shipped' in refusal else ''}{refusal}", r.stdout)

    def test_env_file_branch_a_short_or_shipped_value_in_the_env_file_fails(self):
        self._with_policy()
        for value, refusal in (("a-key-of-thirty-one-bytes-xxxxx", "shorter than 32 bytes"),
                               ("r55-staging-service-key-change-in-prod", "a key this repository has shipped"),
                               ('"demo-service-key-2026"', "a key this repository has shipped")):
            with self.subTest(value=value):
                self._env_file_stack(env_value=value)
                r = self._run()
                self.assertEqual(r.returncode, 1, r.stdout + r.stderr)
                self.assertIn(refusal, r.stdout)
                self.assertIn("docker/.env.production.example", r.stdout)

    def test_env_file_branch_an_empty_placeholder_for_the_operator_passes(self):
        self._with_policy()
        self._env_file_stack()
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_env_file_branch_a_generated_value_passes(self):
        self._with_policy()
        self._env_file_stack(env_value="0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")
        r = self._run()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_repository_reads_the_service_key_policy(self):
        spec = importlib.util.spec_from_file_location("check_env_example_startup_settings", _SCRIPT)
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        reqs = {r.key: r for r in module.api_production_requirements(_REPO)}
        key = reqs["Services:ServiceKey"]
        self.assertTrue(key.refuses_empty)
        self.assertEqual(key.min_bytes, 32)
        self.assertIn("r55-staging-service-key-change-in-prod", key.shipped)
        self.assertIn("platform_internal_secret", key.shipped)

    def test_the_repository_passes(self):
        r = self._run(_REPO)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn("docker/docker-compose.production.yml:platform-api", r.stdout)
        self.assertIn("docker/docker-compose.production.yml:mail", r.stdout)
        # The full stack passes its settings inline, read with docker/.env.full.example (#689).
        self.assertIn("docker/docker-compose.full.yml:platform-api", r.stdout)
        # The verified (digest-pinned) stack, the load-test stack and the root dev stack set the service key inline.
        self.assertIn("docker/docker-compose.verified.yml:platform-api", r.stdout)
        self.assertIn("docker/docker-compose.loadtest.yml:platform-api", r.stdout)
        self.assertIn("docker-compose.yml:platform,", r.stdout)
        # The mail service's reply-mailbox check is read from the code, so the repository run covers it.
        self.assertIn("CsatCapture__ApiBaseAddress (while Imap__Enabled is true)", r.stdout)
        # The reply-token secret is required only with the reply mailbox on (#690).
        self.assertIn("Imap__TokenSigningSecret (while Imap__Enabled is true)", r.stdout)
        self.assertNotIn("Imap__TokenSigningSecret,", r.stdout)


if __name__ == "__main__":
    unittest.main()
