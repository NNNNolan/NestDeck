#include "../src/remote_rdp_bridge.c"

#include <stdio.h>
#include <stdlib.h>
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

static bridge_config valid_bridge_config(void)
{
	bridge_config config;

	memset(&config, 0, sizeof(config));
	config.desktop_width = 1024;
	config.desktop_height = 768;
	config.port = 3389;
	config.use_nla = true;
	config.host = "server.example.test";
	config.username = "user";
	config.password = "password";
	config.domain = "domain";
	return config;
}

static int test_settings_without_gateway(void)
{
	bridge_config config = valid_bridge_config();
	rdpSettings* settings = freerdp_settings_new(0);

	CHECK(settings != NULL, "settings allocation failed");
	CHECK(configure_settings(settings, &config), "configure_settings failed without gateway");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayEnabled) == FALSE,
	      "gateway must stay disabled without a gateway host");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayBypassLocal) == FALSE,
	      "gateway bypass must stay disabled");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_GatewayUsageMethod) ==
	          TSC_PROXY_MODE_NONE_DIRECT,
	      "gateway usage must be none/direct without a gateway");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NlaSecurity) == TRUE,
	      "NLA must follow the session config");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExtSecurity) == TRUE,
	      "extended security must follow NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_TlsSecurity) == FALSE,
	      "TLS fallback must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdpSecurity) == FALSE,
	      "standard RDP security fallback must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdstlsSecurity) == FALSE,
	      "RDSTLS security must be disabled when NLA is required");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AadSecurity) == FALSE,
	      "AAD security must be disabled when NLA is required");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_AuthenticationLevel) != 0,
	      "authentication level must not skip certificate verification");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_IgnoreCertificate) == FALSE,
	      "certificate verification must not be ignored");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AutoAcceptCertificate) == FALSE,
	      "certificates must not be auto-accepted");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_AutoDenyCertificate) == FALSE,
	      "certificate callbacks must not be bypassed");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExternalCertificateManagement) == TRUE,
	      "external certificate management must be enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_CertificateCallbackPreferPEM) == TRUE,
	      "the certificate callback must receive PEM data");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RedirectClipboard) == TRUE,
	      "clipboard redirection must be enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_DeviceRedirection) == FALSE,
	      "device redirection must stay disabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NetworkAutoDetect) == FALSE,
	      "network auto-detection must stay disabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_SupportHeartbeatPdu) == FALSE,
	      "heartbeat support must not require device redirection");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_SupportMultitransport) == FALSE,
	      "multitransport must not require device redirection");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_ClipboardFeatureMask) ==
	          (CLIPRDR_FLAG_LOCAL_TO_REMOTE | CLIPRDR_FLAG_REMOTE_TO_LOCAL |
	           CLIPRDR_FLAG_LOCAL_TO_REMOTE_FILES |
	           CLIPRDR_FLAG_REMOTE_TO_LOCAL_FILES),
	      "clipboard must support text and files in both directions");

	freerdp_settings_free(settings);
	return 0;
}

static int test_settings_with_gateway(void)
{
	bridge_config config = valid_bridge_config();
	rdpSettings* settings = freerdp_settings_new(0);

	config.gateway_enabled = true;
	config.gateway_host = "gateway.example.test";
	config.gateway_port = 443;
	config.gateway_username = "gateway-user";
	config.gateway_password = "gateway-password";
	config.gateway_domain = "gateway-domain";

	CHECK(settings != NULL, "settings allocation failed");
	CHECK(configure_settings(settings, &config), "configure_settings failed with gateway");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayEnabled) == TRUE,
	      "gateway must be enabled with a gateway host");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayBypassLocal) == FALSE,
	      "gateway must not bypass local connections");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_GatewayUsageMethod) ==
	          TSC_PROXY_MODE_DIRECT,
	      "gateway usage must be direct");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_GatewayUseSameCredentials) == FALSE,
	      "gateway credentials must be independent when supplied");
	CHECK(freerdp_settings_get_uint32(settings, FreeRDP_GatewayCredentialsSource) ==
	          TSC_PROXY_CREDS_MODE_USERPASS,
	      "gateway credentials must use user and password");

	freerdp_settings_free(settings);
	return 0;
}

static int test_settings_without_nla(void)
{
	bridge_config config = valid_bridge_config();
	rdpSettings* settings = freerdp_settings_new(0);

	config.use_nla = false;
	CHECK(settings != NULL, "settings allocation failed");
	CHECK(configure_settings(settings, &config), "configure_settings failed without NLA");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_NlaSecurity) == FALSE,
	      "NLA must be disabled when NLA is not requested");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExtSecurity) == FALSE,
	      "extended security must be disabled when NLA is not requested");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_TlsSecurity) == TRUE,
	      "TLS security must remain enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_RdpSecurity) == TRUE,
	      "standard RDP security must remain enabled");
	CHECK(freerdp_settings_get_bool(settings, FreeRDP_ExternalCertificateManagement) == TRUE,
	      "external certificate management must stay enabled without NLA");

	freerdp_settings_free(settings);
	return 0;
}

static int test_input_boundaries(void)
{
	remote_rdp_input_event_v1 event;

	memset(&event, 0, sizeof(event));
	event.type = REMOTE_RDP_INPUT_KEYBOARD;
	event.flags = KBD_FLAGS_EXTENDED | KBD_FLAGS_DOWN;
	event.code = 0x1e;
	CHECK(validate_input_event(&event), "valid keyboard event was rejected");
	event.flags |= 0x0001;
	CHECK(!validate_input_event(&event), "invalid keyboard flags were accepted");
	event.flags = 0;
	event.code = UINT8_MAX + 1u;
	CHECK(!validate_input_event(&event), "wide keyboard code was accepted");

	event.type = REMOTE_RDP_INPUT_UNICODE;
	event.code = UINT16_MAX;
	CHECK(validate_input_event(&event), "valid Unicode event was rejected");

	event.type = REMOTE_RDP_INPUT_MOUSE;
	event.flags = PTR_FLAGS_MOVE;
	event.x = 1023;
	event.y = 767;
	CHECK(validate_input_event(&event), "valid mouse event was rejected");
	event.x = UINT16_MAX + 1u;
	CHECK(!validate_input_event(&event), "mouse x wider than 16 bits was accepted");

	event.type = REMOTE_RDP_INPUT_EXTENDED_MOUSE;
	event.flags = PTR_XFLAGS_DOWN | PTR_XFLAGS_BUTTON1;
	event.x = 0;
	event.y = 0;
	CHECK(validate_input_event(&event), "valid extended mouse event was rejected");
	event.flags |= 0x0004;
	CHECK(!validate_input_event(&event),
	      "invalid extended mouse flags were accepted");

	event.type = REMOTE_RDP_INPUT_FOCUS_IN;
	event.flags = KBD_SYNC_CAPS_LOCK | KBD_SYNC_NUM_LOCK;
	CHECK(validate_input_event(&event), "valid focus flags were rejected");
	event.flags = 0x0010;
	CHECK(!validate_input_event(&event), "invalid focus flags were accepted");

	event.type = REMOTE_RDP_INPUT_SYNCHRONIZE;
	event.flags = KBD_SYNC_SCROLL_LOCK | KBD_SYNC_KANA_LOCK;
	CHECK(validate_input_event(&event), "valid synchronize flags were rejected");
	return 0;
}

static int test_certificate_flag_mapping(void)
{
	const DWORD freerdp_flags =
	    VERIFY_CERT_FLAG_LEGACY | VERIFY_CERT_FLAG_GATEWAY |
	    VERIFY_CERT_FLAG_REDIRECT | VERIFY_CERT_FLAG_MISMATCH |
	    VERIFY_CERT_FLAG_HTTP | VERIFY_CERT_FLAG_CHANGED |
	    VERIFY_CERT_FLAG_MATCH_LEGACY_SHA1 |
	    VERIFY_CERT_FLAG_FP_IS_PEM;
	const uint32_t expected =
	    REMOTE_RDP_CERTIFICATE_FLAG_LEGACY |
	    REMOTE_RDP_CERTIFICATE_FLAG_GATEWAY |
	    REMOTE_RDP_CERTIFICATE_FLAG_REDIRECT |
	    REMOTE_RDP_CERTIFICATE_FLAG_MISMATCH |
	    REMOTE_RDP_CERTIFICATE_FLAG_HTTP |
	    REMOTE_RDP_CERTIFICATE_FLAG_CHANGED |
	    REMOTE_RDP_CERTIFICATE_FLAG_MATCH_LEGACY_SHA1 |
	    REMOTE_RDP_CERTIFICATE_FLAG_PEM;

	CHECK(certificate_flags_from_freerdp(freerdp_flags) == expected,
	      "FreeRDP certificate flags were not mapped to stable bridge flags");
	CHECK(certificate_flags_from_freerdp(VERIFY_CERT_FLAG_NONE) == 0,
	      "empty FreeRDP certificate flags must stay empty");
	return 0;
}

static int test_frame_boundaries(void)
{
	remote_rdp_session session;
	size_t frame_size = 0;
	uint32_t row;

	CHECK(frame_metrics_valid(2, 2, 8, &frame_size) && frame_size == 16,
	      "valid frame metrics were rejected");
	CHECK(!frame_metrics_valid(2, 2, 7, NULL),
	      "frame stride narrower than the row width was accepted");
	CHECK(!frame_metrics_valid(0, 2, 8, NULL), "zero width was accepted");
	CHECK(!frame_metrics_valid(REMOTE_RDP_MAX_DIMENSION + 1u, 1,
	                          (REMOTE_RDP_MAX_DIMENSION + 1u) * 4u, NULL),
	      "oversized desktop width was accepted");

	memset(&session, 0, sizeof(session));
	InitializeSRWLock(&session.frame_lock);
	CHECK(frame_replace(&session, 2, 2, 12, false), "frame allocation failed");
	CHECK(session.frame_ready && session.frame_width == 2 &&
	          session.frame_height == 2 && session.frame_stride == 12 &&
	          session.frame_generation == 1 && session.frame_serial == 0,
	      "frame metadata does not match the allocated frame");

	for (row = 0; row < session.frame_height; row++)
	{
		uint32_t column;
		const uint8_t* destination = session.frame + (size_t)row * session.frame_stride;

		for (column = 0; column < session.frame_width; column++)
			CHECK(destination[(size_t)column * 4u + 3u] == 0xFF,
			      "new frame alpha was not made opaque");
	}

	CHECK(frame_replace(&session, 3, 1, 20, true), "frame generation update failed");
	CHECK(session.frame_generation == 2 && session.frame_serial == 0,
	      "new frame generation must reset the serial");
	frame_clear(&session);
	CHECK(!session.frame_ready && session.frame == NULL,
	      "frame clear did not release the frame");
	return 0;
}

static int terminal_callback_count;
static uint32_t terminal_callback_state;

static void on_terminal_status(void* user, const remote_rdp_status_event_v1* event)
{
	(void)user;
	terminal_callback_count++;
	terminal_callback_state = event->state;
}

static int test_terminal_status_deduplication(void)
{
	remote_rdp_session session;
	status_event_snapshot snapshot;

	terminal_callback_count = 0;
	terminal_callback_state = 0;
	memset(&session, 0, sizeof(session));
	InitializeCriticalSection(&session.control_lock);
	session.callbacks.status = on_terminal_status;

	CHECK(commit_terminal_status(&session, REMOTE_RDP_STATUS_CANCELLED, "cancelled",
	                             &snapshot),
	      "first terminal status was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(!commit_terminal_status(&session, REMOTE_RDP_STATUS_FREERDP_FAILED, "failed",
	                              &snapshot),
	      "second terminal status was committed");
	CHECK(terminal_callback_count == 1 &&
	          terminal_callback_state == REMOTE_RDP_CONNECTION_CANCELLED,
	      "terminal status was not emitted exactly once");

	DeleteCriticalSection(&session.control_lock);
	return 0;
}

int main(void)
{
	if (test_settings_without_gateway() != 0)
		return 1;
	if (test_settings_with_gateway() != 0)
		return 1;
	if (test_settings_without_nla() != 0)
		return 1;
	if (test_input_boundaries() != 0)
		return 1;
	if (test_certificate_flag_mapping() != 0)
		return 1;
	if (test_frame_boundaries() != 0)
		return 1;
	if (test_terminal_status_deduplication() != 0)
		return 1;

	printf("result=pass\n");
	return 0;
}
