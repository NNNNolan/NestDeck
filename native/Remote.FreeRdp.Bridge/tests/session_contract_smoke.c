#include "remote_rdp_bridge.h"

#include <Windows.h>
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

static int status_callback_count;
static int frame_callback_count;
static int certificate_callback_count;
static volatile LONG terminal_callback_count;

static void on_status(void* user, const remote_rdp_status_event_v1* event)
{
	(void)user;
	status_callback_count++;
	if (event->state != REMOTE_RDP_CONNECTION_CONNECTED)
		InterlockedIncrement(&terminal_callback_count);
}

static void on_frame(void* user, const remote_rdp_frame_info_v1* frame)
{
	(void)user;
	(void)frame;
	frame_callback_count++;
}

static void on_certificate(void* user, const remote_rdp_certificate_request_v1* request)
{
	(void)user;
	(void)request;
	certificate_callback_count++;
}

static remote_rdp_utf8_slice_v1 utf8_slice(const char* value)
{
	remote_rdp_utf8_slice_v1 slice;

	slice.data = (const uint8_t*)value;
	slice.length = strlen(value);
	return slice;
}

static remote_rdp_session_config_v1 valid_config(void)
{
	remote_rdp_session_config_v1 config;

	memset(&config, 0, sizeof(config));
	config.size = (uint32_t)sizeof(config);
	config.desktop_width = 1024;
	config.desktop_height = 768;
	config.use_nla = 1;
	config.port = 3389;
	config.host = utf8_slice("127.0.0.1");
	config.username = utf8_slice("contract-user");
	config.password = utf8_slice("contract-password");
	config.domain = utf8_slice("contract-domain");
	return config;
}

static remote_rdp_callbacks_v1 valid_callbacks(void)
{
	remote_rdp_callbacks_v1 callbacks;

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.status = on_status;
	callbacks.frame = on_frame;
	callbacks.certificate = on_certificate;
	return callbacks;
}

static int test_capabilities_and_version(void)
{
	const uint32_t expected_caps =
	    REMOTE_RDP_CAPABILITY_SESSION | REMOTE_RDP_CAPABILITY_FRAME |
	    REMOTE_RDP_CAPABILITY_INPUT | REMOTE_RDP_CAPABILITY_CERTIFICATE |
	    REMOTE_RDP_CAPABILITY_GATEWAY | REMOTE_RDP_CAPABILITY_CLIPBOARD;
	remote_rdp_version_info_v1 info;

	CHECK(remote_rdp_abi_version() == REMOTE_RDP_ABI_VERSION, "ABI version mismatch");
	CHECK(remote_rdp_capabilities() == expected_caps, "capability set mismatch");
	CHECK((expected_caps & REMOTE_RDP_CAPABILITY_RESIZE) == 0,
	      "resize must not be advertised without a resize API");

	memset(&info, 0, sizeof(info));
	CHECK(remote_rdp_get_version_info(NULL, (uint32_t)sizeof(info)) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "version info must reject a null output");
	CHECK(remote_rdp_get_version_info(&info, 0) == REMOTE_RDP_STATUS_BUFFER_TOO_SMALL,
	      "version info must reject a short buffer");
	CHECK(remote_rdp_get_version_info(&info, (uint32_t)sizeof(info)) ==
	          REMOTE_RDP_STATUS_OK,
	      "version info failed");
	CHECK(info.size == sizeof(info) && info.abi_version == REMOTE_RDP_ABI_VERSION,
	      "version info header mismatch");
	CHECK(info.capabilities == expected_caps, "version info capabilities mismatch");
	return 0;
}

static int test_create_validation(void)
{
	remote_rdp_session_config_v1 config = valid_config();
	remote_rdp_callbacks_v1 callbacks = valid_callbacks();
	remote_rdp_session* session = (remote_rdp_session*)(uintptr_t)1;
	remote_rdp_session_config_v1 invalid;

	status_callback_count = 0;
	frame_callback_count = 0;
	certificate_callback_count = 0;

	CHECK(remote_rdp_session_create(&config, &callbacks, NULL) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must require an output pointer");
	CHECK(session == (remote_rdp_session*)(uintptr_t)1,
	      "create must not write through a null output pointer");
	CHECK(remote_rdp_session_create(NULL, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a null config");
	CHECK(session == NULL, "create must clear the output on failure");

	invalid = config;
	invalid.size = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a short config");
	invalid = config;
	invalid.host.data = NULL;
	invalid.host.length = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject an empty host");
	invalid = config;
	invalid.host.data = (const uint8_t*)"";
	invalid.host.length = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject mismatched host pointer and length");
	invalid = config;
	invalid.host.data = (const uint8_t*)"bad\0host";
	invalid.host.length = 9;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject an embedded NUL in a UTF-8 field");
	invalid = config;
	invalid.desktop_width = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a zero width");
	invalid = config;
	invalid.desktop_height = 8193;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject an oversized height");
	invalid = config;
	invalid.port = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a zero server port");
	invalid = config;
	invalid.use_nla = 2;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a non-boolean NLA flag");
	invalid = config;
	invalid.reserved = 1;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a nonzero reserved field");
	invalid = config;
	invalid.gateway_host = utf8_slice("gateway.example.test");
	invalid.gateway_port = 0;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must require a gateway port");
	invalid = config;
	invalid.gateway_port = 3389;
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject gateway settings without a gateway host");
	invalid = config;
	invalid.gateway_username = utf8_slice("gateway-user");
	CHECK(remote_rdp_session_create(&invalid, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject gateway credentials without a gateway host");

	callbacks.reserved = 1;
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject a nonzero callbacks reserved field");
	callbacks.reserved = 0;

	callbacks.size = 0;
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "create must reject short callbacks");

	CHECK(status_callback_count == 0 && frame_callback_count == 0 &&
	          certificate_callback_count == 0,
	      "validation unexpectedly invoked a callback");
	return 0;
}

static int test_lifecycle_without_network(void)
{
	remote_rdp_session_config_v1 config = valid_config();
	remote_rdp_callbacks_v1 callbacks = valid_callbacks();
	remote_rdp_session* session = NULL;
	remote_rdp_input_event_v1 input;
	remote_rdp_rect_v1 rect;
	uint8_t frame_buffer[64];

	CHECK(remote_rdp_session_create(&config, &callbacks, &session) == REMOTE_RDP_STATUS_OK,
	      "create failed");
	CHECK(session != NULL, "create returned a null session");

	memset(&input, 0, sizeof(input));
	input.size = (uint32_t)sizeof(input);
	input.type = REMOTE_RDP_INPUT_KEYBOARD;
	input.flags = 0;
	input.code = 0x1e;
	CHECK(remote_rdp_session_queue_input(NULL, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject a null session");
	CHECK(remote_rdp_session_queue_input(session, NULL) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject a null event");
	input.size = 0;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject a short event");
	input.size = (uint32_t)sizeof(input);
	input.type = 99;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject an unknown event type");
	input.type = REMOTE_RDP_INPUT_KEYBOARD;
	input.flags = 0x0001;
	input.code = 0x1e;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject invalid keyboard flags");
	input.type = REMOTE_RDP_INPUT_KEYBOARD;
	input.flags = 0;
	input.code = UINT8_MAX + 1u;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject a keyboard code wider than 8 bits");
	input.type = REMOTE_RDP_INPUT_KEYBOARD;
	input.flags = 0;
	input.code = 0x1e;
	input.x = 0;
	input.y = 0;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_NOT_CONNECTED,
	      "queue_input must reject input before connection");
	input.type = REMOTE_RDP_INPUT_EXTENDED_MOUSE;
	input.flags = 0x0004;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject invalid extended mouse flags");
	input.flags = 0x8000;
	input.x = UINT16_MAX + 1u;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject coordinates wider than the wire format");
	input.type = REMOTE_RDP_INPUT_FOCUS_IN;
	input.flags = 0x0010;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "queue_input must reject invalid focus flags");
	input.type = REMOTE_RDP_INPUT_KEYBOARD;
	input.flags = 0;
	input.code = 0x1e;
	input.x = 0;
	input.y = 0;
	CHECK(remote_rdp_session_queue_input(session, &input) ==
	          REMOTE_RDP_STATUS_NOT_CONNECTED,
	      "queue_input must reject input before connection");

	memset(&rect, 0, sizeof(rect));
	rect.size = (uint32_t)sizeof(rect);
	rect.width = 1;
	rect.height = 1;
	CHECK(remote_rdp_session_copy_frame(session, NULL, NULL, 0, 0) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "copy_frame must reject a null destination");
	rect.size = 0;
	CHECK(remote_rdp_session_copy_frame(session, &rect, frame_buffer, sizeof(frame_buffer),
	                                    4) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "copy_frame must reject a short rect");
	rect.size = (uint32_t)sizeof(rect);
	CHECK(remote_rdp_session_copy_frame(session, &rect, frame_buffer, sizeof(frame_buffer),
	                                    4) == REMOTE_RDP_STATUS_NOT_CONNECTED,
	      "copy_frame must reject use before connection");

	CHECK(remote_rdp_session_resolve_certificate(session, 1, REMOTE_RDP_CERTIFICATE_DENY) ==
	          REMOTE_RDP_STATUS_CERTIFICATE_NOT_PENDING,
	      "certificate resolution must fail without a pending request");
	CHECK(remote_rdp_session_resolve_certificate(session, 1, 99) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "certificate resolution must reject an unknown decision");
	CHECK(remote_rdp_session_cancel(session, REMOTE_RDP_CANCEL_USER) ==
	          REMOTE_RDP_STATUS_NOT_STARTED,
	      "cancel must reject a session that has not started");
	CHECK(remote_rdp_session_cancel(session, 0) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "cancel must reject an unknown reason");
	CHECK(remote_rdp_session_start(NULL) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "start must reject a null session");
	CHECK(remote_rdp_session_free(NULL) == REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "free must reject a null session");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK, "free failed");

	CHECK(status_callback_count == 0 && frame_callback_count == 0 &&
	          certificate_callback_count == 0,
	      "create or free invoked a callback without a connection");
	return 0;
}

static int test_cancel_emits_terminal_once(void)
{
	remote_rdp_session_config_v1 config = valid_config();
	remote_rdp_callbacks_v1 callbacks = valid_callbacks();
	remote_rdp_session* session = NULL;
	int attempt;

	config.host = utf8_slice("127.0.0.1");
	config.port = 1;
	config.use_nla = 0;
	status_callback_count = 0;
	frame_callback_count = 0;
	certificate_callback_count = 0;
	InterlockedExchange(&terminal_callback_count, 0);

	CHECK(remote_rdp_session_create(&config, &callbacks, &session) == REMOTE_RDP_STATUS_OK,
	      "cancel test session creation failed");
	CHECK(remote_rdp_session_start(session) == REMOTE_RDP_STATUS_OK,
	      "cancel test session start failed");
	CHECK(remote_rdp_session_cancel(session, REMOTE_RDP_CANCEL_USER) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel test request failed");

	for (attempt = 0; attempt < 500 &&
	                   InterlockedCompareExchange(&terminal_callback_count, 0, 0) == 0;
	     attempt++)
	{
		Sleep(10);
	}
	CHECK(InterlockedCompareExchange(&terminal_callback_count, 0, 0) == 1,
	      "cancel must emit exactly one terminal status");

	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "cancel test session free failed");
	Sleep(20);
	CHECK(InterlockedCompareExchange(&terminal_callback_count, 0, 0) == 1,
	      "free must not emit another terminal status");
	return 0;
}

int main(void)
{
	if (test_capabilities_and_version() != 0)
		return 1;
	if (test_create_validation() != 0)
		return 1;
	if (test_lifecycle_without_network() != 0)
		return 1;
	if (test_cancel_emits_terminal_once() != 0)
		return 1;

	printf("result=pass\n");
	return 0;
}
