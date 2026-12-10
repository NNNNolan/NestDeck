#include "../src/remote_rdp_bridge.c"

#include <stdio.h>
#include <string.h>

#define CHECK(expression, message)                 \
	do                                             \
	{                                              \
		if (!(expression))                         \
		{                                          \
			fprintf(stderr, "FAIL: %s\n", message); \
			return 1;                              \
		}                                          \
	} while (0)

static bridge_config security_bridge_config(void)
{
	bridge_config config;

	memset(&config, 0, sizeof(config));
	config.desktop_width = 640;
	config.desktop_height = 480;
	config.port = 3389;
	config.use_nla = true;
	config.host = "server.example.test";
	config.username = "security-user";
	config.password = "security-password";
	config.domain = "security-domain";
	return config;
}

static remote_rdp_utf8_slice_v1 security_utf8_slice(const char* value)
{
	remote_rdp_utf8_slice_v1 slice;

	slice.data = (const uint8_t*)value;
	slice.length = strlen(value);
	return slice;
}

static remote_rdp_session_config_v1 security_api_config(void)
{
	remote_rdp_session_config_v1 config;

	memset(&config, 0, sizeof(config));
	config.size = (uint32_t)sizeof(config);
	config.desktop_width = 640;
	config.desktop_height = 480;
	config.use_nla = 1;
	config.port = 1;
	config.host = security_utf8_slice("127.0.0.1");
	config.username = security_utf8_slice("security-user");
	config.password = security_utf8_slice("security-password");
	config.domain = security_utf8_slice("security-domain");
	return config;
}

static int security_test_nla_no_downgrade(void)
{
	bridge_config config = security_bridge_config();
	rdpSettings* settings = freerdp_settings_new(0);

	CHECK(settings != NULL, "settings allocation failed");
	CHECK(configure_settings(settings, &config), "configure_settings failed with NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NlaSecurity) == TRUE,
	      "NLA must be enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExtSecurity) == TRUE,
	      "extended NLA must be enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_TlsSecurity) == FALSE,
	      "standalone TLS must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdpSecurity) == FALSE,
	      "standard RDP security must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdstlsSecurity) == FALSE,
	      "RDSTLS security must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AadSecurity) == FALSE,
	      "AAD security must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NegotiateSecurityLayer) == TRUE,
	      "security negotiation must not be disabled globally");
	freerdp_settings_free(settings);

	config.use_nla = false;
	settings = freerdp_settings_new(0);
	CHECK(settings != NULL, "settings allocation failed");
	CHECK(configure_settings(settings, &config), "configure_settings failed without NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NlaSecurity) == FALSE,
	      "NLA must be disabled when not requested");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExtSecurity) == FALSE,
	      "extended NLA must be disabled when not requested");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_TlsSecurity) == TRUE,
	      "standalone TLS must remain available without NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdpSecurity) == TRUE,
	      "standard RDP security must remain available without NLA");
	freerdp_settings_free(settings);
	return 0;
}

static int security_test_x509_registration(void)
{
	remote_rdp_session_config_v1 api_config = security_api_config();
	remote_rdp_session session;
	remote_rdp_status failure_status = REMOTE_RDP_STATUS_OK;
	freerdp* instance = NULL;
	rdpSettings* settings = NULL;

	memset(&session, 0, sizeof(session));
	CHECK(copy_config(&api_config, &session.config) == REMOTE_RDP_STATUS_OK,
	      "session config copy failed");

	instance = create_instance(&session, &failure_status);
	CHECK(instance != NULL, "FreeRDP instance creation failed");
	CHECK(instance->context != NULL && instance->context->settings != NULL,
	      "FreeRDP settings were not created");
	CHECK(instance->VerifyX509Certificate == bridge_verify_x509_certificate,
	      "VerifyX509Certificate must be registered");
	CHECK(instance->VerifyCertificateEx == NULL,
	      "legacy VerifyCertificateEx must not be registered");
	CHECK(instance->VerifyChangedCertificateEx == NULL,
	      "legacy VerifyChangedCertificateEx must not be registered");

	settings = instance->context->settings;
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExternalCertificateManagement) == TRUE,
	      "external certificate management must be enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_CertificateCallbackPreferPEM) == TRUE,
	      "certificate callback must receive PEM");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_IgnoreCertificate) == FALSE,
	      "certificate verification must not be ignored");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AutoAcceptCertificate) == FALSE,
	      "certificates must not be auto-accepted");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AutoDenyCertificate) == FALSE,
	      "certificates must not be auto-denied without the application");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_AuthenticationLevel) != 0,
	      "authentication must not skip certificate verification");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_TlsSecurity) == FALSE,
	      "TLS fallback must be disabled with NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdpSecurity) == FALSE,
	      "RDP fallback must be disabled with NLA");

	freerdp_context_free(instance);
	freerdp_free(instance);
	free_config(&session.config);
	return 0;
}

static int security_test_utf8_and_gateway_validation(void)
{
	remote_rdp_session_config_v1 config = security_api_config();
	remote_rdp_session* session = NULL;
	uint8_t* oversized = NULL;
	bridge_config gateway_config = security_bridge_config();
	rdpSettings* settings = NULL;

	config.host.data = NULL;
	config.host.length = 1;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "a null pointer with a nonzero length was accepted");

	config = security_api_config();
	config.host.data = (const uint8_t*)"x";
	config.host.length = 0;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "a non-null pointer with zero length was accepted");

	config = security_api_config();
	config.host.data = (const uint8_t*)"bad\0host";
	config.host.length = sizeof("bad\0host") - 1u;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "an embedded NUL was accepted");

	config = security_api_config();
	config.host.data = (const uint8_t*)"\xC0\x80";
	config.host.length = 2;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "invalid UTF-8 was accepted");

	oversized = (uint8_t*)malloc(REMOTE_RDP_MAX_STRING_BYTES + 1u);
	CHECK(oversized != NULL, "oversized test allocation failed");
	memset(oversized, 'a', REMOTE_RDP_MAX_STRING_BYTES + 1u);
	memset(&config, 0, sizeof(config));
	config = security_api_config();
	config.host.data = oversized;
	config.host.length = REMOTE_RDP_MAX_HOST_BYTES + 1u;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "an oversized host was accepted");
	config.host = security_api_config().host;
	config.username.data = oversized;
	config.username.length = REMOTE_RDP_MAX_STRING_BYTES + 1u;
	CHECK(validate_config(&config) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "an oversized UTF-8 field was accepted");
	free(oversized);
	oversized = NULL;

	config = security_api_config();
	config.gateway_host = security_utf8_slice("gateway.example.test");
	config.gateway_port = 443;
	CHECK(remote_rdp_session_create(&config, NULL, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT &&
	          session == NULL,
	      "a gateway without independent credentials was accepted");
	config.gateway_username = security_utf8_slice("gateway-user");
	CHECK(remote_rdp_session_create(&config, NULL, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT &&
	          session == NULL,
	      "a gateway with a username but no password was accepted");
	config.gateway_username.data = NULL;
	config.gateway_username.length = 0;
	config.gateway_password = security_utf8_slice("gateway-password");
	CHECK(remote_rdp_session_create(&config, NULL, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT &&
	          session == NULL,
	      "a gateway with a password but no username was accepted");

	config = security_api_config();
	config.gateway_host = security_utf8_slice("gateway.example.test");
	config.gateway_port = 443;
	config.gateway_username = security_utf8_slice("gateway-user");
	config.gateway_password = security_utf8_slice("gateway-password");
	CHECK(remote_rdp_session_create(&config, NULL, &session) == REMOTE_RDP_STATUS_OK,
	      "complete independent gateway credentials were rejected");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "valid unstarted gateway session free failed");

	gateway_config.gateway_enabled = true;
	gateway_config.gateway_host = "gateway.example.test";
	gateway_config.gateway_port = 443;
	gateway_config.gateway_username = "gateway-user";
	gateway_config.gateway_password = "gateway-password";
	gateway_config.gateway_domain = NULL;
	settings = freerdp_settings_new(0);
	CHECK(settings != NULL, "gateway settings allocation failed");
	CHECK(configure_settings(settings, &gateway_config), "gateway settings failed");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayUseSameCredentials) == FALSE,
	      "gateway credentials must never silently reuse desktop credentials");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_GatewayUsageMethod) ==
	          TSC_PROXY_MODE_DIRECT,
	      "gateway downgrade must be prevented by direct-only proxy mode");
	freerdp_settings_free(settings);
	return 0;
}

typedef struct security_certificate_context
{
	remote_rdp_session* session;
	int call_count;
	int callback_error;
	uint8_t first_data[256];
	size_t first_length;
	char host[128];
	UINT16 port;
	uint32_t flags[2];
} security_certificate_context;

static void security_certificate_callback(
    void* user, const remote_rdp_certificate_request_v1* request)
{
	security_certificate_context* context = (security_certificate_context*)user;
	int32_t resolve_status = REMOTE_RDP_STATUS_INTERNAL_ERROR;
	uint32_t decision = REMOTE_RDP_CERTIFICATE_DENY;
	const size_t host_length = strlen(request->host);

	context->call_count++;
	if (context->call_count > 2 || request->certificate_data == NULL ||
	    request->certificate_length == 0 ||
	    request->certificate_length > sizeof(context->first_data) ||
	    host_length >= sizeof(context->host) ||
	    (request->flags & REMOTE_RDP_CERTIFICATE_FLAG_PEM) == 0)
	{
		context->callback_error = 1;
	}
	else
	{
		memcpy(context->host, request->host, host_length + 1);
		context->port = request->port;
		context->flags[context->call_count - 1] = request->flags;
		if (context->call_count == 1)
		{
			context->first_length = request->certificate_length;
			memcpy(context->first_data, request->certificate_data,
			       request->certificate_length);
			decision = REMOTE_RDP_CERTIFICATE_ACCEPT_STORE;
		}
		else if (request->certificate_length == context->first_length &&
		         memcmp(request->certificate_data, context->first_data,
		                context->first_length) == 0)
		{
			decision = REMOTE_RDP_CERTIFICATE_ACCEPT_ONCE;
		}
	}

	resolve_status = remote_rdp_session_resolve_certificate(
	    context->session, request->request_id, decision);
	if (resolve_status != REMOTE_RDP_STATUS_OK)
		context->callback_error = 1;
}

static int security_test_x509_callback_pin_policy(void)
{
	static const uint8_t first_pem[] =
	    "-----BEGIN CERTIFICATE-----\r\n"
	    "Zmlyc3QtY2VydGlmaWNhdGU=\r\n"
	    "-----END CERTIFICATE-----\r\n";
	static const uint8_t second_pem[] =
	    "-----BEGIN CERTIFICATE-----\r\n"
	    "c2Vjb25kLWNlcnRpZmljYXRl\r\n"
	    "-----END CERTIFICATE-----\r\n";
	const DWORD first_flags = VERIFY_CERT_FLAG_LEGACY | VERIFY_CERT_FLAG_HTTP;
	const DWORD second_flags =
	    VERIFY_CERT_FLAG_GATEWAY | VERIFY_CERT_FLAG_REDIRECT |
	    VERIFY_CERT_FLAG_MISMATCH;
	remote_rdp_session session;
	bridge_context context;
	freerdp instance;
	security_certificate_context certificate_context;
	int first_result = 0;
	int second_result = 0;
	int invalid_result = 0;

	memset(&session, 0, sizeof(session));
	memset(&context, 0, sizeof(context));
	memset(&instance, 0, sizeof(instance));
	memset(&certificate_context, 0, sizeof(certificate_context));
	InitializeCriticalSection(&session.control_lock);
	InitializeConditionVariable(&session.certificate_cv);
	session.callbacks.certificate = security_certificate_callback;
	session.callbacks.user = &certificate_context;
	certificate_context.session = &session;
	context.session = &session;
	instance.context = &context.context;

	first_result = bridge_verify_x509_certificate(
	    &instance, first_pem, sizeof(first_pem) - 1u, "server.example.test", 3389,
	    first_flags);
	CHECK(first_result == REMOTE_RDP_CERTIFICATE_ACCEPT_STORE,
	      "first certificate presentation was not accepted");
	CHECK(certificate_context.call_count == 1 && certificate_context.callback_error == 0,
	      "first certificate callback did not receive valid data");
	CHECK(strcmp(certificate_context.host, "server.example.test") == 0 &&
	          certificate_context.port == 3389,
	      "certificate callback hostname or port was not preserved");
	CHECK(certificate_context.flags[0] ==
	          (REMOTE_RDP_CERTIFICATE_FLAG_LEGACY |
	           REMOTE_RDP_CERTIFICATE_FLAG_HTTP |
	           REMOTE_RDP_CERTIFICATE_FLAG_PEM),
	      "first certificate purpose flags were not preserved");
	CHECK(certificate_context.first_length == sizeof(first_pem) - 1u,
	      "PEM length was not preserved");

	second_result = bridge_verify_x509_certificate(
	    &instance, second_pem, sizeof(second_pem) - 1u, "server.example.test", 3389,
	    second_flags);
	CHECK(second_result == REMOTE_RDP_CERTIFICATE_DENY,
	      "changed pinned certificate was not denied by the application callback");
	CHECK(certificate_context.call_count == 2 && certificate_context.callback_error == 0,
	      "changed certificate presentation did not reach the unified callback");
	CHECK(certificate_context.flags[1] ==
	          (REMOTE_RDP_CERTIFICATE_FLAG_GATEWAY |
	           REMOTE_RDP_CERTIFICATE_FLAG_REDIRECT |
	           REMOTE_RDP_CERTIFICATE_FLAG_MISMATCH |
	           REMOTE_RDP_CERTIFICATE_FLAG_PEM),
	      "changed certificate purpose flags were not preserved");

	invalid_result = bridge_verify_x509_certificate(
	    &instance, NULL, 1, "server.example.test", 3389, VERIFY_CERT_FLAG_NONE);
	CHECK(invalid_result == REMOTE_RDP_CERTIFICATE_DENY,
	      "missing certificate data was not denied");
	invalid_result = bridge_verify_x509_certificate(
	    &instance, first_pem, 0, "server.example.test", 3389, VERIFY_CERT_FLAG_NONE);
	CHECK(invalid_result == REMOTE_RDP_CERTIFICATE_DENY,
	      "zero certificate length was not denied");
	invalid_result = bridge_verify_x509_certificate(
	    &instance, first_pem, REMOTE_RDP_MAX_CERTIFICATE_BYTES + 1u,
	    "server.example.test", 3389, VERIFY_CERT_FLAG_NONE);
	CHECK(invalid_result == REMOTE_RDP_CERTIFICATE_DENY,
	      "oversized certificate payload was not denied");
	CHECK(certificate_context.call_count == 2,
	      "invalid certificate payloads must not reach the application");

	DeleteCriticalSection(&session.control_lock);
	return 0;
}

static volatile LONG security_terminal_count;
static volatile LONG security_callback_free_status;
static volatile LONG security_attempt_free_in_callback;
static remote_rdp_session* security_lifecycle_session;
static uint32_t security_terminal_state;
static uint32_t security_terminal_cancel_reason;

static void security_status_callback(void* user,
                                     const remote_rdp_status_event_v1* event)
{
	(void)user;
	if (event->state == REMOTE_RDP_CONNECTION_CONNECTED)
		return;

	InterlockedIncrement(&security_terminal_count);
	security_terminal_state = event->state;
	security_terminal_cancel_reason = event->cancel_reason;

	if (InterlockedCompareExchange(&security_attempt_free_in_callback, 0, 0) != 0 &&
	    InterlockedExchange(&security_attempt_free_in_callback, 0) != 0)
	{
		const int32_t status = remote_rdp_session_free(security_lifecycle_session);
		InterlockedExchange(&security_callback_free_status, status);
	}
}

static remote_rdp_session* security_create_started_session(void)
{
	remote_rdp_session_config_v1 config = security_api_config();
	remote_rdp_callbacks_v1 callbacks;
	remote_rdp_session* session = NULL;

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.status = security_status_callback;
	config.use_nla = 0;

	if (remote_rdp_session_create(&config, &callbacks, &session) != REMOTE_RDP_STATUS_OK)
		return NULL;
	if (remote_rdp_session_start(session) != REMOTE_RDP_STATUS_OK)
	{
		remote_rdp_session_free(session);
		return NULL;
	}
	return session;
}

static void security_reset_lifecycle(void)
{
	InterlockedExchange(&security_terminal_count, 0);
	InterlockedExchange(&security_callback_free_status, 0);
	InterlockedExchange(&security_attempt_free_in_callback, 0);
	security_lifecycle_session = NULL;
	security_terminal_state = 0;
	security_terminal_cancel_reason = REMOTE_RDP_CANCEL_NONE;
}

static int security_test_free_started_emits_terminal_once(void)
{
	remote_rdp_session* session = NULL;
	int32_t status = REMOTE_RDP_STATUS_INTERNAL_ERROR;

	security_reset_lifecycle();
	session = security_create_started_session();
	CHECK(session != NULL, "started session creation failed");
	status = remote_rdp_session_free(session);
	CHECK(status == REMOTE_RDP_STATUS_OK, "free on a started session failed");
	CHECK(InterlockedCompareExchange(&security_terminal_count, 0, 0) == 1,
	      "free on a started session must produce exactly one terminal status");
	CHECK(security_terminal_state == REMOTE_RDP_CONNECTION_CANCELLED,
	      "free terminal status must be CANCELLED");
	CHECK(security_terminal_cancel_reason == REMOTE_RDP_CANCEL_SHUTDOWN,
	      "free terminal status must report SHUTDOWN");
	Sleep(50);
	CHECK(InterlockedCompareExchange(&security_terminal_count, 0, 0) == 1,
	      "callbacks continued after free returned");
	return 0;
}

static int security_test_free_in_callback_rejected(void)
{
	remote_rdp_session* session = NULL;
	int attempt = 0;

	security_reset_lifecycle();
	session = security_create_started_session();
	CHECK(session != NULL, "started session creation failed");
	security_lifecycle_session = session;
	InterlockedExchange(&security_attempt_free_in_callback, 1);
	CHECK(remote_rdp_session_cancel(session, REMOTE_RDP_CANCEL_USER) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel request failed");

	for (attempt = 0; attempt < 500 &&
	                   InterlockedCompareExchange(&security_terminal_count, 0, 0) == 0;
	     attempt++)
	{
		Sleep(10);
	}
	CHECK(InterlockedCompareExchange(&security_terminal_count, 0, 0) == 1,
	      "cancel did not produce exactly one terminal status");
	CHECK(InterlockedCompareExchange(&security_callback_free_status, 0, 0) ==
	          REMOTE_RDP_STATUS_BLOCKED_IN_CALLBACK,
	      "free inside a callback was not rejected");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "post-callback free failed");
	Sleep(50);
	CHECK(InterlockedCompareExchange(&security_terminal_count, 0, 0) == 1,
	      "post-callback free emitted another terminal status");
	return 0;
}

static int security_test_unstarted_free_has_no_terminal(void)
{
	remote_rdp_session_config_v1 config = security_api_config();
	remote_rdp_callbacks_v1 callbacks;
	remote_rdp_session* session = NULL;

	security_reset_lifecycle();
	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.status = security_status_callback;
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) == REMOTE_RDP_STATUS_OK,
	      "unstarted session creation failed");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "free on an unstarted session failed");
	CHECK(InterlockedCompareExchange(&security_terminal_count, 0, 0) == 0,
	      "free on an unstarted handle must not fabricate a terminal status");
	return 0;
}

int main(void)
{
	if (security_test_nla_no_downgrade() != 0)
		return 1;
	if (security_test_x509_registration() != 0)
		return 1;
	if (security_test_utf8_and_gateway_validation() != 0)
		return 1;
	if (security_test_x509_callback_pin_policy() != 0)
		return 1;
	if (security_test_free_started_emits_terminal_once() != 0)
		return 1;
	if (security_test_free_in_callback_rejected() != 0)
		return 1;
	if (security_test_unstarted_free_has_no_terminal() != 0)
		return 1;

	printf("result=pass\n");
	return 0;
}
