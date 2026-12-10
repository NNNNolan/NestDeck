#include "remote_rdp_bridge.h"

#include <Windows.h>

#include <stdio.h>
#include <string.h>

#define EXPECTED_CONNECT_FAILED_ERROR 0x00020006u

#define CHECK(expression, message)                 \
	do                                             \
	{                                              \
		if (!(expression))                         \
		{                                          \
			fprintf(stderr, "FAIL: %s\n", message); \
			return 1;                              \
		}                                          \
	} while (0)

typedef struct start_status
{
	volatile LONG received;
	uint32_t state;
	int32_t status;
	uint32_t freerdp_error;
} start_status;

static start_status g_start_status;
static remote_rdp_session* g_session;

static remote_rdp_utf8_slice_v1 utf8_slice(const char* value)
{
	remote_rdp_utf8_slice_v1 slice;

	slice.data = (const uint8_t*)value;
	slice.length = strlen(value);
	return slice;
}

static void on_status(void* user, const remote_rdp_status_event_v1* event)
{
	start_status* status = (start_status*)user;

	if (status == NULL || event == NULL ||
	    event->state == REMOTE_RDP_CONNECTION_CONNECTED)
		return;

	status->state = event->state;
	status->status = event->status;
	status->freerdp_error = event->freerdp_error;
	InterlockedExchange(&status->received, 1);
}

static void on_frame(void* user, const remote_rdp_frame_info_v1* frame)
{
	(void)user;
	(void)frame;
}

static void on_certificate(void* user,
                           const remote_rdp_certificate_request_v1* request)
{
	(void)user;
	if (g_session != NULL && request != NULL)
		(void)remote_rdp_session_resolve_certificate(
		    g_session, request->request_id, REMOTE_RDP_CERTIFICATE_DENY);
}

int main(void)
{
	remote_rdp_session_config_v1 config;
	remote_rdp_callbacks_v1 callbacks;
	remote_rdp_session* session = NULL;
	int attempt;

	memset(&config, 0, sizeof(config));
	config.size = (uint32_t)sizeof(config);
	config.desktop_width = 640;
	config.desktop_height = 480;
	config.port = 1;
	config.host = utf8_slice("127.0.0.1");
	config.username = utf8_slice("winsock-regression");

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.user = &g_start_status;
	callbacks.status = on_status;
	callbacks.frame = on_frame;
	callbacks.certificate = on_certificate;

	memset(&g_start_status, 0, sizeof(g_start_status));
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_OK,
	      "session creation failed");
	g_session = session;
	CHECK(remote_rdp_session_start(session) == REMOTE_RDP_STATUS_OK,
	      "session start failed");

	for (attempt = 0; attempt < 1000 &&
	                   InterlockedCompareExchange(&g_start_status.received, 0, 0) == 0;
	     attempt++)
		Sleep(10);

	CHECK(InterlockedCompareExchange(&g_start_status.received, 0, 0) == 1,
	      "start did not emit a terminal status");
	CHECK(g_start_status.state == REMOTE_RDP_CONNECTION_FAILED,
	      "loopback start did not terminate as failed");
	CHECK(g_start_status.status == REMOTE_RDP_STATUS_FREERDP_FAILED,
	      "loopback transport failure was not reported as FreeRDP failed");
	CHECK(g_start_status.freerdp_error == EXPECTED_CONNECT_FAILED_ERROR,
	      "start did not initialize Winsock before FreeRDP address resolution");

	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "session free failed");
	g_session = NULL;
	printf("result=pass\n");
	return 0;
}
