#include "remote_rdp_bridge.h"
#include "clipboard_internal.h"

#include <freerdp/addin.h>
#include <freerdp/constants.h>
#include <freerdp/codec/color.h>
#include <freerdp/client.h>
#include <freerdp/client/channels.h>
#include <freerdp/client/cliprdr.h>
#include <freerdp/channels/channels.h>
#include <freerdp/channels/cliprdr.h>
#include <freerdp/event.h>
#include <freerdp/freerdp.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/input.h>
#include <freerdp/locale/locale.h>
#include <freerdp/settings.h>
#include <freerdp/update.h>
#include <winpr/version.h>

#include <winsock2.h>
#include <windows.h>

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#if !defined(_WIN64)
#error "Remote.FreeRdp.Bridge ABI v1 requires a Windows x64 build"
#endif

#define REMOTE_RDP_INPUT_QUEUE_CAPACITY 256u
#define REMOTE_RDP_INPUT_BATCH_CAPACITY 64u
#define REMOTE_RDP_EVENT_LOOP_TIMEOUT_MS 10u
#define REMOTE_RDP_MAX_DIMENSION 8192u
#define REMOTE_RDP_MAX_STRING_BYTES 32768u
#define REMOTE_RDP_MAX_HOST_BYTES 4096u
#define REMOTE_RDP_MAX_CERTIFICATE_BYTES (4u * 1024u * 1024u)
#define REMOTE_RDP_MAX_FRAME_BYTES \
	((size_t)REMOTE_RDP_MAX_DIMENSION * REMOTE_RDP_MAX_DIMENSION * 4u)

#define REMOTE_RDP_KEYBOARD_FLAGS_MASK \
	(KBD_FLAGS_EXTENDED | KBD_FLAGS_EXTENDED1 | KBD_FLAGS_DOWN | KBD_FLAGS_RELEASE)
#define REMOTE_RDP_MOUSE_FLAGS_MASK                                                  \
	(PTR_FLAGS_DOWN | PTR_FLAGS_BUTTON1 | PTR_FLAGS_BUTTON2 | PTR_FLAGS_BUTTON3 | \
	 PTR_FLAGS_WHEEL | PTR_FLAGS_HWHEEL | PTR_FLAGS_WHEEL_NEGATIVE | PTR_FLAGS_MOVE | \
	 WheelRotationMask)
#define REMOTE_RDP_EXTENDED_MOUSE_FLAGS_MASK \
	(PTR_XFLAGS_DOWN | PTR_XFLAGS_BUTTON1 | PTR_XFLAGS_BUTTON2)
#define REMOTE_RDP_TOGGLE_FLAGS_MASK \
	(KBD_SYNC_SCROLL_LOCK | KBD_SYNC_NUM_LOCK | KBD_SYNC_CAPS_LOCK | KBD_SYNC_KANA_LOCK)

#if defined(REMOTE_RDP_BRIDGE_TESTING)
typedef bool (*test_input_send_fn)(void* user, const remote_rdp_input_event_v1* event);

static test_input_send_fn g_test_input_send = NULL;
static void* g_test_input_send_user = NULL;
static BOOL (*g_test_wait_condition)(CONDITION_VARIABLE* condition, CRITICAL_SECTION* lock,
                                     DWORD milliseconds) = NULL;
static BOOL (*g_test_abort_instance)(remote_rdp_session* session) = NULL;
#endif

typedef struct bridge_config
{
	uint32_t desktop_width;
	uint32_t desktop_height;
	uint16_t port;
	uint16_t gateway_port;
	bool use_nla;
	bool gateway_enabled;
	char* host;
	char* username;
	char* password;
	char* domain;
	char* gateway_host;
	char* gateway_username;
	char* gateway_password;
	char* gateway_domain;
} bridge_config;

struct remote_rdp_session
{
	bridge_config config;
	remote_rdp_callbacks_v1 callbacks;

	CRITICAL_SECTION control_lock;
	CONDITION_VARIABLE certificate_cv;
	SRWLOCK abort_lock;
	SRWLOCK frame_lock;
	SRWLOCK input_lock;
	SRWLOCK input_send_lock;

	HANDLE thread;
	DWORD thread_id;
	bool started;
	bool destroying;
	bool connected;
	bool cancelled;
	bool terminal_emitted;
	bool callback_active;
	DWORD callback_thread_id;
	uint32_t callback_depth;
	uint32_t cancel_reason;

	uint64_t next_certificate_request_id;
	uint64_t pending_certificate_request_id;
	bool pending_certificate_resolved;
	uint32_t pending_certificate_decision;

	remote_rdp_status runtime_status;
	uint32_t freerdp_error;
	uint32_t logon_error_info;
	uint32_t logon_error_type;
	freerdp* active_instance;
	bridge_clipboard* clipboard;

	uint8_t* frame;
	size_t frame_size;
	uint32_t frame_width;
	uint32_t frame_height;
	uint32_t frame_stride;
	uint64_t frame_generation;
	uint64_t frame_serial;
	bool frame_ready;

	remote_rdp_input_event_v1 input_queue[REMOTE_RDP_INPUT_QUEUE_CAPACITY];
	size_t input_count;
};

typedef struct bridge_context
{
	rdpContext context;
	remote_rdp_session* session;
} bridge_context;

typedef struct status_event_snapshot
{
	uint32_t state;
	remote_rdp_status status;
	uint32_t cancel_reason;
	uint32_t freerdp_error;
	uint32_t logon_error_info;
	uint32_t logon_error_type;
	const char* detail;
} status_event_snapshot;

static bool session_is_cancelled(remote_rdp_session* session);

static void copy_version_string(char* destination, size_t capacity, const char* source)
{
	size_t length;

	if (capacity == 0)
		return;

	if (source == NULL)
	{
		destination[0] = '\0';
		return;
	}

	length = strlen(source);
	if (length >= capacity)
		length = capacity - 1;

	memcpy(destination, source, length);
	destination[length] = '\0';
}

static bool utf8_bytes_valid(const uint8_t* data, size_t length)
{
	size_t index = 0;

	while (index < length)
	{
		const uint8_t first = data[index];
		uint32_t codepoint = 0;
		size_t continuation_count = 0;
		uint32_t minimum = 0;
		size_t part = 0;

		if (first == 0)
			return false;
		if (first < 0x80)
		{
			index++;
			continue;
		}
		if (first >= 0xC2 && first <= 0xDF)
		{
			codepoint = first & 0x1Fu;
			continuation_count = 1;
			minimum = 0x80;
		}
		else if (first >= 0xE0 && first <= 0xEF)
		{
			codepoint = first & 0x0Fu;
			continuation_count = 2;
			minimum = 0x800;
		}
		else if (first >= 0xF0 && first <= 0xF4)
		{
			codepoint = first & 0x07u;
			continuation_count = 3;
			minimum = 0x10000;
		}
		else
			return false;

		if (continuation_count > length - index - 1u)
			return false;
		for (part = 1; part <= continuation_count; part++)
		{
			const uint8_t next = data[index + part];
			if ((next & 0xC0u) != 0x80u)
				return false;
			codepoint = (codepoint << 6) | (next & 0x3Fu);
		}
		if (codepoint < minimum || codepoint > 0x10FFFFu ||
		    (codepoint >= 0xD800u && codepoint <= 0xDFFFu))
			return false;
		index += continuation_count + 1u;
	}
	return true;
}

static bool utf8_slice_valid(const remote_rdp_utf8_slice_v1* value, size_t max_length)
{
	if (value->length > max_length)
		return false;
	if (value->length == 0)
		return value->data == NULL;
	if (value->data == NULL)
		return false;
	return utf8_bytes_valid(value->data, value->length);
}

static int32_t copy_utf8_slice(const remote_rdp_utf8_slice_v1* source, char** destination)
{
	char* copy = NULL;

	*destination = NULL;
	if (source->length == 0)
		return REMOTE_RDP_STATUS_OK;

	copy = (char*)malloc(source->length + 1u);
	if (copy == NULL)
		return REMOTE_RDP_STATUS_OUT_OF_MEMORY;
	memcpy(copy, source->data, source->length);
	copy[source->length] = '\0';
	*destination = copy;
	return REMOTE_RDP_STATUS_OK;
}

static void free_secret(char** secret)
{
	char* value = *secret;

	*secret = NULL;
	if (value == NULL)
		return;

	SecureZeroMemory(value, strlen(value));
	free(value);
}

static void free_config(bridge_config* config)
{
	free(config->host);
	free(config->username);
	free_secret(&config->password);
	free(config->domain);
	free(config->gateway_host);
	free(config->gateway_username);
	free_secret(&config->gateway_password);
	free(config->gateway_domain);
	memset(config, 0, sizeof(*config));
}

static int32_t validate_config(const remote_rdp_session_config_v1* config)
{
	const bool has_gateway_host = config->gateway_host.length > 0;
	const bool has_gateway_credentials =
	    config->gateway_username.length > 0 || config->gateway_password.length > 0 ||
	    config->gateway_domain.length > 0;
	const uint64_t pixel_count =
	    (uint64_t)config->desktop_width * (uint64_t)config->desktop_height;

	if (config->reserved != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (config->desktop_width == 0 || config->desktop_height == 0 ||
	    config->desktop_width > REMOTE_RDP_MAX_DIMENSION ||
	    config->desktop_height > REMOTE_RDP_MAX_DIMENSION ||
	    pixel_count > (uint64_t)REMOTE_RDP_MAX_DIMENSION * REMOTE_RDP_MAX_DIMENSION)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (config->use_nla > 1 || config->port == 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (!utf8_slice_valid(&config->host, REMOTE_RDP_MAX_HOST_BYTES) ||
	    config->host.length == 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	if (!utf8_slice_valid(&config->username, REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->password, REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->domain, REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->gateway_host, REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->gateway_username, REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->gateway_password,
	                      REMOTE_RDP_MAX_STRING_BYTES) ||
	    !utf8_slice_valid(&config->gateway_domain, REMOTE_RDP_MAX_STRING_BYTES))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	if (has_gateway_host)
	{
		if (config->gateway_port == 0 || config->gateway_username.length == 0 ||
		    config->gateway_password.length == 0)
			return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	else if (config->gateway_port != 0 || has_gateway_credentials)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	return REMOTE_RDP_STATUS_OK;
}

static int32_t copy_config(const remote_rdp_session_config_v1* source, bridge_config* destination)
{
	int32_t status = REMOTE_RDP_STATUS_OK;

	memset(destination, 0, sizeof(*destination));
	destination->desktop_width = source->desktop_width;
	destination->desktop_height = source->desktop_height;
	destination->port = source->port;
	destination->gateway_port = source->gateway_port;
	destination->use_nla = source->use_nla != 0;
	destination->gateway_enabled = source->gateway_host.length > 0;

	status = copy_utf8_slice(&source->host, &destination->host);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->username, &destination->username);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->password,
		                         &destination->password);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->domain, &destination->domain);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->gateway_host, &destination->gateway_host);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->gateway_username, &destination->gateway_username);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->gateway_password,
		                         &destination->gateway_password);
	if (status == REMOTE_RDP_STATUS_OK)
		status = copy_utf8_slice(&source->gateway_domain,
		                         &destination->gateway_domain);

	if (status != REMOTE_RDP_STATUS_OK)
		free_config(destination);

	return status;
}

static remote_rdp_session* session_from_context(rdpContext* context)
{
	bridge_context* bridge = (bridge_context*)context;

	if (bridge == NULL)
		return NULL;
	return bridge->session;
}

static void bridge_channel_connected(void* context, const ChannelConnectedEventArgs* event)
{
	remote_rdp_session* session = session_from_context((rdpContext*)context);

	if (session == NULL || event == NULL || event->name == NULL)
		return;
	if (strcmp(event->name, CLIPRDR_SVC_CHANNEL_NAME) == 0 && event->pInterface != NULL)
		bridge_clipboard_channel_connected(session->clipboard,
		                                   (CliprdrClientContext*)event->pInterface);
}

static void bridge_channel_disconnected(void* context,
                                        const ChannelDisconnectedEventArgs* event)
{
	remote_rdp_session* session = session_from_context((rdpContext*)context);

	if (session == NULL || event == NULL || event->name == NULL)
		return;
	if (strcmp(event->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
		bridge_clipboard_channel_disconnected(session->clipboard,
		                                      (CliprdrClientContext*)event->pInterface);
}

static void set_runtime_status_locked(remote_rdp_session* session, remote_rdp_status status)
{
	if (session->runtime_status == REMOTE_RDP_STATUS_OK)
		session->runtime_status = status;
}

static void set_runtime_status(remote_rdp_session* session, remote_rdp_status status)
{
	EnterCriticalSection(&session->control_lock);
	set_runtime_status_locked(session, status);
	LeaveCriticalSection(&session->control_lock);
}

static bool begin_callback(remote_rdp_session* session)
{
	EnterCriticalSection(&session->control_lock);
	session->callback_active = true;
	session->callback_thread_id = GetCurrentThreadId();
	session->callback_depth++;
	LeaveCriticalSection(&session->control_lock);
	return true;
}

static void end_callback(remote_rdp_session* session)
{
	EnterCriticalSection(&session->control_lock);
	if (session->callback_depth > 0)
		session->callback_depth--;
	if (session->callback_depth == 0)
	{
		session->callback_active = false;
		session->callback_thread_id = 0;
	}
	LeaveCriticalSection(&session->control_lock);
}

static void fill_status_snapshot_locked(remote_rdp_session* session,
                                        status_event_snapshot* snapshot, uint32_t state,
                                        remote_rdp_status status, const char* detail)
{
	memset(snapshot, 0, sizeof(*snapshot));
	snapshot->state = state;
	snapshot->status = status;
	snapshot->cancel_reason = session->cancel_reason;
	snapshot->freerdp_error = session->freerdp_error;
	snapshot->logon_error_info = session->logon_error_info;
	snapshot->logon_error_type = session->logon_error_type;
	snapshot->detail = detail;
}

static void emit_status_snapshot(remote_rdp_session* session,
                                 const status_event_snapshot* snapshot)
{
	remote_rdp_status_event_v1 event;
	const char* error_name = NULL;
	const char* error_category = NULL;

	if (session->callbacks.status == NULL)
		return;

	if (snapshot->freerdp_error != 0)
	{
		error_name = freerdp_get_last_error_name(snapshot->freerdp_error);
		error_category = freerdp_get_last_error_category(snapshot->freerdp_error);
	}

	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.state = snapshot->state;
	event.cancel_reason = snapshot->cancel_reason;
	event.freerdp_error = snapshot->freerdp_error;
	event.status = (int32_t)snapshot->status;
	event.logon_error_info = snapshot->logon_error_info;
	event.logon_error_type = snapshot->logon_error_type;
	event.freerdp_error_name = error_name;
	event.freerdp_error_category = error_category;
	event.detail = snapshot->detail;

	if (begin_callback(session))
	{
		session->callbacks.status(session->callbacks.user, &event);
		end_callback(session);
	}
}

static bool commit_connected_status(remote_rdp_session* session,
                                    status_event_snapshot* snapshot)
{
	bool committed = false;

	EnterCriticalSection(&session->control_lock);
	if (!session->terminal_emitted && !session->cancelled && !session->destroying)
	{
		session->connected = true;
		fill_status_snapshot_locked(session, snapshot, REMOTE_RDP_CONNECTION_CONNECTED,
		                            REMOTE_RDP_STATUS_OK, NULL);
		committed = true;
	}
	LeaveCriticalSection(&session->control_lock);
	return committed;
}

static bool commit_terminal_status(remote_rdp_session* session, remote_rdp_status requested_status,
                                   const char* requested_detail,
                                   status_event_snapshot* snapshot)
{
	remote_rdp_status terminal_status = REMOTE_RDP_STATUS_INTERNAL_ERROR;
	uint32_t terminal_state = REMOTE_RDP_CONNECTION_FAILED;
	const char* detail = requested_detail;
	bool was_connected = false;

	EnterCriticalSection(&session->control_lock);
	if (session->terminal_emitted)
	{
		LeaveCriticalSection(&session->control_lock);
		return false;
	}

	was_connected = session->connected;
	session->terminal_emitted = true;
	session->connected = false;

	if (session->cancelled || session->destroying ||
	    requested_status == REMOTE_RDP_STATUS_CANCELLED)
	{
		terminal_state = REMOTE_RDP_CONNECTION_CANCELLED;
		terminal_status = REMOTE_RDP_STATUS_CANCELLED;
		detail = "cancelled";
	}
	else if (session->runtime_status != REMOTE_RDP_STATUS_OK)
	{
		terminal_state = REMOTE_RDP_CONNECTION_FAILED;
		terminal_status = session->runtime_status;
	}
	else if (requested_status != REMOTE_RDP_STATUS_OK)
	{
		terminal_state = REMOTE_RDP_CONNECTION_FAILED;
		terminal_status = requested_status;
	}
	else if (was_connected)
	{
		terminal_state = REMOTE_RDP_CONNECTION_DISCONNECTED;
		terminal_status = REMOTE_RDP_STATUS_OK;
		detail = NULL;
	}

	fill_status_snapshot_locked(session, snapshot, terminal_state, terminal_status, detail);
	LeaveCriticalSection(&session->control_lock);
	return true;
}

static BOOL abort_connect_context(remote_rdp_session* session, rdpContext* context)
{
	(void)session;
#if defined(REMOTE_RDP_BRIDGE_TESTING)
	if (g_test_abort_instance != NULL)
		return g_test_abort_instance(session);
#endif
	return freerdp_abort_connect_context(context);
}

static BOOL abort_active_instance(remote_rdp_session* session)
{
	freerdp* instance = NULL;
	BOOL result = TRUE;

	AcquireSRWLockExclusive(&session->abort_lock);
	EnterCriticalSection(&session->control_lock);
	instance = session->active_instance;
	LeaveCriticalSection(&session->control_lock);

	if (instance == NULL)
		result = TRUE;
	else if (instance->context == NULL)
		result = FALSE;
	else
		result = abort_connect_context(session, instance->context);

	ReleaseSRWLockExclusive(&session->abort_lock);
	return result;
}

static void detach_active_instance(remote_rdp_session* session, freerdp* instance)
{
	AcquireSRWLockExclusive(&session->abort_lock);
	EnterCriticalSection(&session->control_lock);
	if (session->active_instance == instance)
		session->active_instance = NULL;
	LeaveCriticalSection(&session->control_lock);
	ReleaseSRWLockExclusive(&session->abort_lock);
}

static BOOL bridge_pre_connect(freerdp* instance)
{
	remote_rdp_session* session = NULL;
	bool cancelled = false;

	if (instance == NULL || instance->context == NULL)
		return FALSE;
	session = session_from_context(instance->context);
	if (session == NULL)
		return FALSE;

	EnterCriticalSection(&session->control_lock);
	cancelled = session->cancelled || session->destroying;
	LeaveCriticalSection(&session->control_lock);

	if (cancelled)
	{
		if (!abort_connect_context(session, instance->context))
			set_runtime_status(session, REMOTE_RDP_STATUS_PLATFORM_FAILED);
		return FALSE;
	}
	if (instance->context->pubSub == NULL)
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
		return FALSE;
	}
	if (PubSub_SubscribeChannelConnected(instance->context->pubSub,
	                                     bridge_channel_connected) < 0)
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
		return FALSE;
	}
	if (PubSub_SubscribeChannelDisconnected(instance->context->pubSub,
	                                        bridge_channel_disconnected) < 0)
	{
		PubSub_UnsubscribeChannelConnected(instance->context->pubSub,
		                                   bridge_channel_connected);
		set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
		return FALSE;
	}
	return TRUE;
}

static BOOL bridge_redirect(freerdp* instance)
{
	(void)instance;
	return FALSE;
}

static bool desktop_dimensions_valid(uint32_t width, uint32_t height)
{
	if (width == 0 || height == 0 || width > REMOTE_RDP_MAX_DIMENSION ||
	    height > REMOTE_RDP_MAX_DIMENSION)
		return false;
	return (uint64_t)width * height <=
	       (uint64_t)REMOTE_RDP_MAX_DIMENSION * REMOTE_RDP_MAX_DIMENSION;
}

static bool frame_metrics_valid(uint32_t width, uint32_t height, uint32_t stride,
                                size_t* frame_size)
{
	size_t size = 0;

	if (!desktop_dimensions_valid(width, height))
		return false;
	if (width > UINT32_MAX / 4u || stride < width * 4u)
		return false;
	if (height > SIZE_MAX / stride)
		return false;
	size = (size_t)stride * height;
	if (size > REMOTE_RDP_MAX_FRAME_BYTES)
		return false;
	if (frame_size != NULL)
		*frame_size = size;
	return true;
}

static void set_frame_alpha_opaque(uint8_t* frame, uint32_t width, uint32_t height,
                                   size_t stride)
{
	uint32_t row = 0;
	uint32_t column = 0;

	for (row = 0; row < height; row++)
	{
		uint8_t* destination = frame + (size_t)row * stride;

		for (column = 0; column < width; column++)
			destination[(size_t)column * 4u + 3u] = 0xFF;
	}
}

static BOOL frame_replace(remote_rdp_session* session, uint32_t width, uint32_t height,
                          uint32_t stride, bool new_generation)
{
	uint8_t* replacement = NULL;
	uint8_t* previous = NULL;
	size_t size = 0;

	if (!frame_metrics_valid(width, height, stride, &size))
		return FALSE;

	replacement = (uint8_t*)calloc(1, size);
	if (replacement == NULL)
		return FALSE;
	set_frame_alpha_opaque(replacement, width, height, stride);

	AcquireSRWLockExclusive(&session->frame_lock);
	previous = session->frame;
	session->frame = replacement;
	session->frame_size = size;
	session->frame_width = width;
	session->frame_height = height;
	session->frame_stride = stride;
	if (new_generation)
	{
		session->frame_generation++;
		if (session->frame_generation == 0)
			session->frame_generation = 1;
	}
	else
	{
		session->frame_generation = 1;
		session->frame_serial = 0;
	}
	session->frame_ready = true;
	ReleaseSRWLockExclusive(&session->frame_lock);

	free(previous);
	return TRUE;
}

static BOOL bridge_desktop_resize(rdpContext* context);
static BOOL bridge_end_paint(rdpContext* context);

static void frame_clear(remote_rdp_session* session)
{
	uint8_t* previous = NULL;

	AcquireSRWLockExclusive(&session->frame_lock);
	previous = session->frame;
	session->frame = NULL;
	session->frame_size = 0;
	session->frame_width = 0;
	session->frame_height = 0;
	session->frame_stride = 0;
	session->frame_ready = false;
	ReleaseSRWLockExclusive(&session->frame_lock);

	free(previous);
}

static BOOL bridge_post_connect(freerdp* instance)
{
	remote_rdp_session* session = NULL;
	rdpContext* context = NULL;
	rdpGdi* gdi = NULL;
	rdpSettings* settings = NULL;
	uint32_t width = 0;
	uint32_t height = 0;

	if (instance == NULL || instance->context == NULL)
		return FALSE;

	session = session_from_context(instance->context);
	context = instance->context;
	settings = context->settings;
	if (session == NULL || settings == NULL)
		return FALSE;

	width = freerdp_settings_get_uint32(settings, FreeRDP_DesktopWidth);
	height = freerdp_settings_get_uint32(settings, FreeRDP_DesktopHeight);
	if (!desktop_dimensions_valid(width, height))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (!gdi_init_ex(instance, PIXEL_FORMAT_BGRA32, 0, NULL, NULL))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	gdi = context->gdi;
	if (gdi == NULL || gdi->primary_buffer == NULL || gdi->width <= 0 || gdi->height <= 0 ||
	    !frame_metrics_valid((uint32_t)gdi->width, (uint32_t)gdi->height, gdi->stride, NULL))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (!frame_replace(session, (uint32_t)gdi->width, (uint32_t)gdi->height, gdi->stride,
	                   false))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_OUT_OF_MEMORY);
		return FALSE;
	}

	context->update->EndPaint = bridge_end_paint;
	context->update->DesktopResize = bridge_desktop_resize;
	return TRUE;
}

static BOOL bridge_desktop_resize(rdpContext* context)
{
	remote_rdp_session* session = NULL;
	rdpGdi* gdi = NULL;
	uint32_t width = 0;
	uint32_t height = 0;

	if (context == NULL || context->settings == NULL || context->gdi == NULL)
		return FALSE;

	session = session_from_context(context);
	gdi = context->gdi;
	width = freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopWidth);
	height = freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopHeight);
	if (session == NULL || !desktop_dimensions_valid(width, height))
	{
		if (session != NULL)
			set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (!gdi_resize_ex(gdi, width, height, 0, gdi->dstFormat, NULL, NULL))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (gdi->primary_buffer == NULL ||
	    !frame_metrics_valid(width, height, gdi->stride, NULL))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (!frame_replace(session, width, height, gdi->stride, true))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_OUT_OF_MEMORY);
		return FALSE;
	}

	return TRUE;
}

static bool dirty_bounds_from_gdi(const rdpGdi* gdi, uint32_t* x, uint32_t* y, uint32_t* width,
                                  uint32_t* height)
{
	const HGDI_DC hdc = gdi->primary->hdc;
	const HGDI_WND hwnd = hdc->hwnd;
	uint32_t left = UINT32_MAX;
	uint32_t top = UINT32_MAX;
	uint32_t right = 0;
	uint32_t bottom = 0;
	int index = 0;

	if (hwnd == NULL || hwnd->invalid == NULL || hwnd->invalid->null || hwnd->ninvalid <= 0 ||
	    hwnd->cinvalid == NULL)
		return false;

	for (index = 0; index < hwnd->ninvalid; index++)
	{
		int64_t left64 = hwnd->cinvalid[index].x;
		int64_t top64 = hwnd->cinvalid[index].y;
		int64_t right64 = left64 + hwnd->cinvalid[index].w;
		int64_t bottom64 = top64 + hwnd->cinvalid[index].h;
		uint32_t clipped_left;
		uint32_t clipped_top;
		uint32_t clipped_right;
		uint32_t clipped_bottom;

		if (hwnd->cinvalid[index].w <= 0 || hwnd->cinvalid[index].h <= 0)
			continue;
		if (left64 < 0)
			left64 = 0;
		if (top64 < 0)
			top64 = 0;
		if (right64 > gdi->width)
			right64 = gdi->width;
		if (bottom64 > gdi->height)
			bottom64 = gdi->height;
		if (left64 >= right64 || top64 >= bottom64)
			continue;

		clipped_left = (uint32_t)left64;
		clipped_top = (uint32_t)top64;
		clipped_right = (uint32_t)right64;
		clipped_bottom = (uint32_t)bottom64;
		if (clipped_left < left)
			left = clipped_left;
		if (clipped_top < top)
			top = clipped_top;
		if (clipped_right > right)
			right = clipped_right;
		if (clipped_bottom > bottom)
			bottom = clipped_bottom;
	}

	if (left >= right || top >= bottom)
		return false;

	*x = left;
	*y = top;
	*width = right - left;
	*height = bottom - top;
	return true;
}

static BOOL bridge_end_paint(rdpContext* context)
{
	remote_rdp_session* session = NULL;
	rdpGdi* gdi = NULL;
	remote_rdp_frame_info_v1 frame;
	uint32_t dirty_x = 0;
	uint32_t dirty_y = 0;
	uint32_t dirty_width = 0;
	uint32_t dirty_height = 0;
	bool frame_matches = false;

	if (context == NULL)
		return FALSE;

	session = session_from_context(context);
	gdi = context->gdi;
	if (session == NULL || gdi == NULL || gdi->primary == NULL ||
	    gdi->primary->hdc == NULL || gdi->primary_buffer == NULL || gdi->width <= 0 ||
	    gdi->height <= 0 || gdi->stride <= 0 ||
	    gdi->stride < (uint32_t)gdi->width * 4u)
	{
		if (session != NULL)
			set_runtime_status(session, REMOTE_RDP_STATUS_GDI_FAILED);
		return FALSE;
	}

	if (!dirty_bounds_from_gdi(gdi, &dirty_x, &dirty_y, &dirty_width, &dirty_height))
		return TRUE;

	AcquireSRWLockExclusive(&session->frame_lock);
	frame_matches = session->frame_ready && session->frame != NULL &&
	                session->frame_width == (uint32_t)gdi->width &&
	                session->frame_height == (uint32_t)gdi->height &&
	                session->frame_stride == gdi->stride;
	ReleaseSRWLockExclusive(&session->frame_lock);

	if (!frame_matches && !frame_replace(session, (uint32_t)gdi->width, (uint32_t)gdi->height,
	                                     gdi->stride, true))
	{
		set_runtime_status(session, REMOTE_RDP_STATUS_OUT_OF_MEMORY);
		return FALSE;
	}

	memset(&frame, 0, sizeof(frame));
	AcquireSRWLockExclusive(&session->frame_lock);
	if (!session->frame_ready || session->frame == NULL ||
	    session->frame_width != (uint32_t)gdi->width ||
	    session->frame_height != (uint32_t)gdi->height ||
	    session->frame_stride != gdi->stride)
	{
		ReleaseSRWLockExclusive(&session->frame_lock);
		set_runtime_status(session, REMOTE_RDP_STATUS_INTERNAL_ERROR);
		return FALSE;
	}

	{
		const size_t source_stride = gdi->stride;
		const size_t destination_stride = session->frame_stride;
		const size_t row_bytes = (size_t)dirty_width * 4u;
		const size_t source_offset =
		    (size_t)dirty_y * source_stride + (size_t)dirty_x * 4u;
		const size_t destination_offset =
		    (size_t)dirty_y * destination_stride + (size_t)dirty_x * 4u;
		const uint8_t* source = gdi->primary_buffer + source_offset;
		uint8_t* destination = session->frame + destination_offset;
		uint32_t row = 0;
		uint32_t column = 0;

		for (row = 0; row < dirty_height; row++)
		{
			uint8_t* destination_row = destination + (size_t)row * destination_stride;

			memcpy(destination_row, source + (size_t)row * source_stride, row_bytes);
			for (column = 0; column < dirty_width; column++)
				destination_row[(size_t)column * 4u + 3u] = 0xFF;
		}
	}

	session->frame_serial++;
	if (session->frame_serial == 0)
		session->frame_serial = 1;
	frame.size = (uint32_t)sizeof(frame);
	frame.width = session->frame_width;
	frame.height = session->frame_height;
	frame.stride = session->frame_stride;
	frame.format = REMOTE_RDP_PIXEL_FORMAT_BGRA32;
	frame.dirty_x = dirty_x;
	frame.dirty_y = dirty_y;
	frame.dirty_width = dirty_width;
	frame.dirty_height = dirty_height;
	frame.generation = session->frame_generation;
	frame.serial = session->frame_serial;
	ReleaseSRWLockExclusive(&session->frame_lock);

	if (session->callbacks.frame != NULL && begin_callback(session))
	{
		session->callbacks.frame(session->callbacks.user, &frame);
		end_callback(session);
	}

	return TRUE;
}

static void bridge_post_disconnect(freerdp* instance)
{
	if (instance == NULL || instance->context == NULL)
		return;
	if (instance->context->pubSub != NULL)
	{
		PubSub_UnsubscribeChannelConnected(instance->context->pubSub,
		                                   bridge_channel_connected);
		PubSub_UnsubscribeChannelDisconnected(instance->context->pubSub,
		                                      bridge_channel_disconnected);
	}
	if (instance->context->gdi != NULL)
		gdi_free(instance);
}

static int bridge_logon_error_info(freerdp* instance, UINT32 data, UINT32 type)
{
	remote_rdp_session* session = NULL;

	if (instance == NULL || instance->context == NULL)
		return 0;
	session = session_from_context(instance->context);
	if (session == NULL)
		return 0;

	EnterCriticalSection(&session->control_lock);
	session->logon_error_info = data;
	session->logon_error_type = type;
	LeaveCriticalSection(&session->control_lock);
	return 1;
}

static uint32_t certificate_flags_from_freerdp(DWORD flags)
{
	uint32_t bridge_flags = 0;

	if ((flags & VERIFY_CERT_FLAG_LEGACY) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_LEGACY;
	if ((flags & VERIFY_CERT_FLAG_GATEWAY) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_GATEWAY;
	if ((flags & VERIFY_CERT_FLAG_REDIRECT) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_REDIRECT;
	if ((flags & VERIFY_CERT_FLAG_MISMATCH) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_MISMATCH;
	if ((flags & VERIFY_CERT_FLAG_HTTP) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_HTTP;
	if ((flags & VERIFY_CERT_FLAG_CHANGED) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_CHANGED;
	if ((flags & VERIFY_CERT_FLAG_MATCH_LEGACY_SHA1) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_MATCH_LEGACY_SHA1;
	if ((flags & VERIFY_CERT_FLAG_FP_IS_PEM) != 0)
		bridge_flags |= REMOTE_RDP_CERTIFICATE_FLAG_PEM;

	return bridge_flags;
}

static BOOL wait_condition_variable(CONDITION_VARIABLE* condition,
                                    CRITICAL_SECTION* lock, DWORD milliseconds)
{
#if defined(REMOTE_RDP_BRIDGE_TESTING)
	if (g_test_wait_condition != NULL)
		return g_test_wait_condition(condition, lock, milliseconds);
#endif
	return SleepConditionVariableCS(condition, lock, milliseconds);
}

static DWORD request_certificate(remote_rdp_session* session, uint32_t kind, const char* host,
                                 UINT16 port, const uint8_t* certificate_data,
                                 size_t certificate_length, uint32_t flags)
{
	remote_rdp_certificate_request_v1 request;
	uint64_t request_id = 0;
	uint32_t decision = REMOTE_RDP_CERTIFICATE_DENY;
	bool wait_failed = false;

	if (session->callbacks.certificate == NULL || certificate_data == NULL ||
	    certificate_length == 0 || certificate_length > REMOTE_RDP_MAX_CERTIFICATE_BYTES)
		return REMOTE_RDP_CERTIFICATE_DENY;

	EnterCriticalSection(&session->control_lock);
	if (session->cancelled || session->destroying)
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_CERTIFICATE_DENY;
	}
	request_id = ++session->next_certificate_request_id;
	if (request_id == 0)
		request_id = ++session->next_certificate_request_id;
	session->pending_certificate_request_id = request_id;
	session->pending_certificate_resolved = false;
	session->pending_certificate_decision = REMOTE_RDP_CERTIFICATE_DENY;
	LeaveCriticalSection(&session->control_lock);

	memset(&request, 0, sizeof(request));
	request.size = (uint32_t)sizeof(request);
	request.kind = kind;
	request.flags = (uint32_t)flags;
	request.port = port;
	request.request_id = request_id;
	request.host = host;
	request.certificate_data = certificate_data;
	request.certificate_length = certificate_length;

	if (begin_callback(session))
	{
		session->callbacks.certificate(session->callbacks.user, &request);
		end_callback(session);
	}

	EnterCriticalSection(&session->control_lock);
	while (!session->pending_certificate_resolved && !session->cancelled &&
	       !session->destroying)
	{
		if (!wait_condition_variable(&session->certificate_cv, &session->control_lock,
		                             INFINITE))
		{
			wait_failed = true;
			break;
		}
	}
	if (wait_failed)
		set_runtime_status_locked(session, REMOTE_RDP_STATUS_PLATFORM_FAILED);
	else if (session->pending_certificate_resolved)
		decision = session->pending_certificate_decision;
	session->pending_certificate_request_id = 0;
	session->pending_certificate_resolved = false;
	session->pending_certificate_decision = REMOTE_RDP_CERTIFICATE_DENY;
	LeaveCriticalSection(&session->control_lock);

	if (decision > REMOTE_RDP_CERTIFICATE_ACCEPT_ONCE)
		decision = REMOTE_RDP_CERTIFICATE_DENY;
	return (DWORD)decision;
}

static int bridge_verify_x509_certificate(freerdp* instance, const BYTE* data, size_t length,
                                          const char* hostname, UINT16 port, DWORD flags)
{
	remote_rdp_session* session = NULL;

	if (instance == NULL || instance->context == NULL || data == NULL || length == 0 ||
	    length > REMOTE_RDP_MAX_CERTIFICATE_BYTES || hostname == NULL || hostname[0] == '\0')
		return REMOTE_RDP_CERTIFICATE_DENY;
	session = session_from_context(instance->context);
	if (session == NULL)
		return REMOTE_RDP_CERTIFICATE_DENY;

	return (int)request_certificate(
	    session, (flags & VERIFY_CERT_FLAG_CHANGED) != 0
	                 ? REMOTE_RDP_CERTIFICATE_CHANGED
	                 : REMOTE_RDP_CERTIFICATE_UNKNOWN,
	    hostname, port, data, length,
	    certificate_flags_from_freerdp(flags) | REMOTE_RDP_CERTIFICATE_FLAG_PEM);
}

static bool set_string_if_present(rdpSettings* settings, FreeRDP_Settings_Keys_String key,
                                  const char* value)
{
	if (value == NULL)
		return true;
	return freerdp_settings_set_string(settings, key, value) != FALSE;
}

static bool configure_settings(rdpSettings* settings, const bridge_config* config)
{
	const BOOL use_nla = config->use_nla ? TRUE : FALSE;
	const BOOL allow_non_nla_security = config->use_nla ? FALSE : TRUE;

	if (!freerdp_settings_set_string(settings, FreeRDP_ServerHostname, config->host) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, config->port))
		return false;
	if (!set_string_if_present(settings, FreeRDP_Username, config->username) ||
	    !set_string_if_present(settings, FreeRDP_Password, config->password) ||
	    !set_string_if_present(settings, FreeRDP_Domain, config->domain) ||
	    !freerdp_settings_set_string(settings, FreeRDP_ClientHostname, "Remote"))
		return false;

	if (!freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, config->desktop_width) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, config->desktop_height) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_ColorDepth, 32) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_OsMajorType, OSMAJORTYPE_WINDOWS) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_OsMinorType, OSMINORTYPE_WINDOWS_NT) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_ConnectionType, CONNECTION_TYPE_LAN) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_KeyboardLayout, ENGLISH_UNITED_STATES) ||
	    !freerdp_settings_set_uint32(settings, FreeRDP_AuthenticationLevel, 1))
		return false;

	if (!freerdp_settings_set_bool(settings, FreeRDP_SoftwareGdi, TRUE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_DeactivateClientDecoding, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_AutoReconnectionEnabled, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_SupportDynamicChannels, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_SupportDisplayControl, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_DynamicResolutionUpdate, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_SupportMonitorLayoutPdu, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_Fullscreen, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_AudioPlayback, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_DeviceRedirection, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_RedirectClipboard, TRUE) ||
	    !freerdp_settings_set_uint32(
	        settings, FreeRDP_ClipboardFeatureMask,
	        CLIPRDR_FLAG_LOCAL_TO_REMOTE | CLIPRDR_FLAG_REMOTE_TO_LOCAL |
	            CLIPRDR_FLAG_LOCAL_TO_REMOTE_FILES |
	            CLIPRDR_FLAG_REMOTE_TO_LOCAL_FILES) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_CompressionEnabled, TRUE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_BitmapCacheEnabled, TRUE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_NetworkAutoDetect, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_SupportHeartbeatPdu, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_SupportMultitransport, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_IgnoreCertificate, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_AutoAcceptCertificate, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_AutoDenyCertificate, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_ExternalCertificateManagement, TRUE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_CertificateCallbackPreferPEM, TRUE))
		return false;

	if (!freerdp_settings_set_bool(settings, FreeRDP_NlaSecurity, use_nla) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_ExtSecurity, use_nla) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_TlsSecurity,
	                               allow_non_nla_security) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_RdpSecurity,
	                               allow_non_nla_security) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_RdstlsSecurity, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_AadSecurity, FALSE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_NegotiateSecurityLayer, TRUE) ||
	    !freerdp_settings_set_bool(settings, FreeRDP_MstscCookieMode, TRUE))
		return false;

	if (config->gateway_enabled)
	{
		if (!freerdp_settings_set_string(settings, FreeRDP_GatewayHostname,
		                                 config->gateway_host) ||
		    !freerdp_settings_set_uint32(settings, FreeRDP_GatewayPort,
		                                 config->gateway_port) ||
		    !freerdp_settings_set_bool(settings, FreeRDP_GatewayUseSameCredentials,
		                               FALSE) ||
		    !freerdp_settings_set_uint32(settings, FreeRDP_GatewayCredentialsSource,
		                                 TSC_PROXY_CREDS_MODE_USERPASS) ||
		    !set_string_if_present(settings, FreeRDP_GatewayUsername,
		                           config->gateway_username) ||
		    !set_string_if_present(settings, FreeRDP_GatewayPassword,
		                           config->gateway_password) ||
		    !set_string_if_present(settings, FreeRDP_GatewayDomain, config->gateway_domain) ||
		    !freerdp_set_gateway_usage_method(settings, TSC_PROXY_MODE_DIRECT))
			return false;
	}
	else if (!freerdp_set_gateway_usage_method(settings, TSC_PROXY_MODE_NONE_DIRECT))
		return false;

	return true;
}

static freerdp* create_instance(remote_rdp_session* session, remote_rdp_status* failure_status)
{
	freerdp* instance = NULL;
	bridge_context* bridge = NULL;

	instance = freerdp_new();
	if (instance == NULL)
	{
		*failure_status = REMOTE_RDP_STATUS_OUT_OF_MEMORY;
		return NULL;
	}

	instance->ContextSize = sizeof(bridge_context);
	if (!freerdp_context_new(instance) || instance->context == NULL)
	{
		*failure_status = REMOTE_RDP_STATUS_FREERDP_FAILED;
		freerdp_free(instance);
		return NULL;
	}

	bridge = (bridge_context*)instance->context;
	bridge->session = session;
	if (!configure_settings(instance->context->settings, &session->config))
	{
		*failure_status = REMOTE_RDP_STATUS_FREERDP_FAILED;
		freerdp_context_free(instance);
		freerdp_free(instance);
		return NULL;
	}
	free_secret(&session->config.password);
	free_secret(&session->config.gateway_password);

	if (freerdp_register_addin_provider(freerdp_channels_load_static_addin_entry, 0) < 0)
	{
		*failure_status = REMOTE_RDP_STATUS_FREERDP_FAILED;
		freerdp_context_free(instance);
		freerdp_free(instance);
		return NULL;
	}
	instance->LoadChannels = freerdp_client_load_channels;
	instance->PreConnect = bridge_pre_connect;
	instance->PostConnect = bridge_post_connect;
	instance->PostDisconnect = bridge_post_disconnect;
	instance->Redirect = bridge_redirect;
	instance->VerifyX509Certificate = bridge_verify_x509_certificate;
	instance->LogonErrorInfo = bridge_logon_error_info;
	return instance;
}

static void clear_instance_credentials(freerdp* instance)
{
	rdpSettings* settings = NULL;

	if (instance == NULL || instance->context == NULL)
		return;
	settings = instance->context->settings;
	if (settings == NULL)
		return;

	(void)freerdp_settings_set_string(settings, FreeRDP_Password, NULL);
	(void)freerdp_settings_set_string(settings, FreeRDP_GatewayPassword, NULL);
}

static bool flags_allowed(uint32_t flags, uint32_t mask)
{
	return flags <= UINT16_MAX && (flags & ~mask) == 0;
}

static bool input_event_has_position(uint32_t type)
{
	return type == REMOTE_RDP_INPUT_MOUSE || type == REMOTE_RDP_INPUT_EXTENDED_MOUSE;
}

static bool mouse_position_allowed(uint32_t width, uint32_t height,
                                   const remote_rdp_input_event_v1* event)
{
	return event->x < width && event->y < height;
}

static bool current_frame_position_allowed(remote_rdp_session* session,
                                           const remote_rdp_input_event_v1* event,
                                           bool* frame_ready)
{
	bool allowed = false;

	AcquireSRWLockShared(&session->frame_lock);
	*frame_ready = session->frame_ready && session->frame != NULL;
	allowed = *frame_ready &&
	          mouse_position_allowed(session->frame_width, session->frame_height, event);
	ReleaseSRWLockShared(&session->frame_lock);
	return allowed;
}

static bool validate_input_event(const remote_rdp_input_event_v1* event)
{
	switch (event->type)
	{
		case REMOTE_RDP_INPUT_KEYBOARD:
			return flags_allowed(event->flags, REMOTE_RDP_KEYBOARD_FLAGS_MASK) &&
			       event->code <= UINT8_MAX;
		case REMOTE_RDP_INPUT_UNICODE:
			return flags_allowed(event->flags, REMOTE_RDP_KEYBOARD_FLAGS_MASK) &&
			       event->code <= UINT16_MAX;
		case REMOTE_RDP_INPUT_MOUSE:
			return flags_allowed(event->flags, REMOTE_RDP_MOUSE_FLAGS_MASK) &&
			       event->x <= UINT16_MAX && event->y <= UINT16_MAX;
		case REMOTE_RDP_INPUT_EXTENDED_MOUSE:
			return flags_allowed(event->flags, REMOTE_RDP_EXTENDED_MOUSE_FLAGS_MASK) &&
			       event->x <= UINT16_MAX && event->y <= UINT16_MAX;
		case REMOTE_RDP_INPUT_FOCUS_IN:
			return flags_allowed(event->flags, REMOTE_RDP_TOGGLE_FLAGS_MASK);
		case REMOTE_RDP_INPUT_SYNCHRONIZE:
			return flags_allowed(event->flags, REMOTE_RDP_TOGGLE_FLAGS_MASK);
		default:
			return false;
	}
}

static bool send_input_event(rdpInput* input, const remote_rdp_input_event_v1* event)
{
	switch (event->type)
	{
		case REMOTE_RDP_INPUT_KEYBOARD:
			return freerdp_input_send_keyboard_event(input, (UINT16)event->flags,
			                                         (UINT8)event->code) != FALSE;
		case REMOTE_RDP_INPUT_UNICODE:
			return freerdp_input_send_unicode_keyboard_event(input, (UINT16)event->flags,
			                                                 (UINT16)event->code) != FALSE;
		case REMOTE_RDP_INPUT_MOUSE:
			return freerdp_input_send_mouse_event(input, (UINT16)event->flags, (UINT16)event->x,
			                                      (UINT16)event->y) != FALSE;
		case REMOTE_RDP_INPUT_EXTENDED_MOUSE:
			return freerdp_input_send_extended_mouse_event(
			           input, (UINT16)event->flags, (UINT16)event->x, (UINT16)event->y) != FALSE;
		case REMOTE_RDP_INPUT_FOCUS_IN:
			return freerdp_input_send_focus_in_event(input, (UINT16)event->flags) != FALSE;
		case REMOTE_RDP_INPUT_SYNCHRONIZE:
			return freerdp_input_send_synchronize_event(input, event->flags) != FALSE;
		default:
			return false;
	}
}

static bool dispatch_input_event(rdpInput* input, const remote_rdp_input_event_v1* event)
{
#if defined(REMOTE_RDP_BRIDGE_TESTING)
	if (g_test_input_send != NULL)
		return g_test_input_send(g_test_input_send_user, event);
#endif
	return send_input_event(input, event);
}

static void discard_queued_input(remote_rdp_session* session)
{
	AcquireSRWLockExclusive(&session->input_lock);
	session->input_count = 0;
	ReleaseSRWLockExclusive(&session->input_lock);
}

static remote_rdp_status send_pending_input(remote_rdp_session* session)
{
	remote_rdp_input_event_v1 batch[REMOTE_RDP_INPUT_BATCH_CAPACITY];
	rdpInput* input = NULL;
	freerdp* instance = NULL;
	remote_rdp_status status = REMOTE_RDP_STATUS_OK;
	size_t count = 0;
	size_t index = 0;

	AcquireSRWLockExclusive(&session->input_send_lock);
	EnterCriticalSection(&session->control_lock);
	if (session->cancelled || session->destroying)
	{
		discard_queued_input(session);
		LeaveCriticalSection(&session->control_lock);
		ReleaseSRWLockExclusive(&session->input_send_lock);
		return REMOTE_RDP_STATUS_CANCELLED;
	}
	if (!session->connected)
	{
		discard_queued_input(session);
		LeaveCriticalSection(&session->control_lock);
		ReleaseSRWLockExclusive(&session->input_send_lock);
		return REMOTE_RDP_STATUS_NOT_CONNECTED;
	}

	instance = session->active_instance;
	if (instance == NULL || instance->context == NULL)
	{
		set_runtime_status_locked(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
		discard_queued_input(session);
		LeaveCriticalSection(&session->control_lock);
		ReleaseSRWLockExclusive(&session->input_send_lock);
		return REMOTE_RDP_STATUS_FREERDP_FAILED;
	}
	input = instance->context->input;
	if (input == NULL)
	{
		set_runtime_status_locked(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
		discard_queued_input(session);
		LeaveCriticalSection(&session->control_lock);
		ReleaseSRWLockExclusive(&session->input_send_lock);
		return REMOTE_RDP_STATUS_FREERDP_FAILED;
	}

	AcquireSRWLockExclusive(&session->input_lock);
	count = session->input_count;
	if (count > REMOTE_RDP_INPUT_BATCH_CAPACITY)
		count = REMOTE_RDP_INPUT_BATCH_CAPACITY;
	if (count == 0)
	{
		ReleaseSRWLockExclusive(&session->input_lock);
		LeaveCriticalSection(&session->control_lock);
		ReleaseSRWLockExclusive(&session->input_send_lock);
		return REMOTE_RDP_STATUS_OK;
	}
	memcpy(batch, session->input_queue, count * sizeof(batch[0]));
	session->input_count -= count;
	if (session->input_count > 0)
	{
		memmove(session->input_queue, session->input_queue + count,
		        session->input_count * sizeof(session->input_queue[0]));
	}
	ReleaseSRWLockExclusive(&session->input_lock);
	LeaveCriticalSection(&session->control_lock);

	for (index = 0; index < count; index++)
	{
		if (session_is_cancelled(session))
		{
			status = REMOTE_RDP_STATUS_CANCELLED;
			break;
		}
		if (input_event_has_position(batch[index].type))
		{
			bool frame_ready = false;

			if (!current_frame_position_allowed(session, &batch[index], &frame_ready))
			{
				if (!frame_ready)
				{
					status = REMOTE_RDP_STATUS_INTERNAL_ERROR;
					break;
				}
				continue;
			}
		}
		if (!dispatch_input_event(input, &batch[index]))
		{
			status = REMOTE_RDP_STATUS_FREERDP_FAILED;
			break;
		}
	}

	EnterCriticalSection(&session->control_lock);
	if (session->cancelled || session->destroying)
		status = REMOTE_RDP_STATUS_CANCELLED;
	else if (status != REMOTE_RDP_STATUS_OK && status != REMOTE_RDP_STATUS_CANCELLED)
		set_runtime_status_locked(session, status);
	if (status != REMOTE_RDP_STATUS_OK)
		discard_queued_input(session);
	LeaveCriticalSection(&session->control_lock);

	ReleaseSRWLockExclusive(&session->input_send_lock);
	return status;
}

static bool session_is_cancelled(remote_rdp_session* session)
{
	bool cancelled = false;

	EnterCriticalSection(&session->control_lock);
	cancelled = session->cancelled || session->destroying;
	LeaveCriticalSection(&session->control_lock);
	return cancelled;
}

static remote_rdp_status run_event_loop(remote_rdp_session* session, freerdp* instance)
{
	rdpContext* context = instance->context;

	while (!session_is_cancelled(session))
	{
		HANDLE handles[MAXIMUM_WAIT_OBJECTS];
		DWORD handle_count = 0;
		DWORD wait_result = WAIT_FAILED;
		remote_rdp_status input_status = REMOTE_RDP_STATUS_OK;

		input_status = send_pending_input(session);
		if (input_status != REMOTE_RDP_STATUS_OK)
			return input_status;
		if (bridge_clipboard_process(session->clipboard) &&
		    (context->channels == NULL ||
		     !freerdp_channels_check_fds(context->channels, instance)))
		{
			set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
			return REMOTE_RDP_STATUS_FREERDP_FAILED;
		}

		handle_count = freerdp_get_event_handles(context, handles, MAXIMUM_WAIT_OBJECTS);
		if (handle_count == 0 || handle_count > MAXIMUM_WAIT_OBJECTS)
		{
			set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
			return REMOTE_RDP_STATUS_FREERDP_FAILED;
		}

		wait_result =
		    WaitForMultipleObjects(handle_count, handles, FALSE, REMOTE_RDP_EVENT_LOOP_TIMEOUT_MS);
		if (wait_result == WAIT_FAILED)
		{
			set_runtime_status(session, REMOTE_RDP_STATUS_PLATFORM_FAILED);
			return REMOTE_RDP_STATUS_PLATFORM_FAILED;
		}

		if (!freerdp_check_event_handles(context))
		{
			set_runtime_status(session, REMOTE_RDP_STATUS_FREERDP_FAILED);
			return REMOTE_RDP_STATUS_FREERDP_FAILED;
		}
		if (freerdp_shall_disconnect_context(context))
			return REMOTE_RDP_STATUS_OK;
	}

	return REMOTE_RDP_STATUS_CANCELLED;
}

static DWORD WINAPI session_thread(LPVOID parameter)
{
	remote_rdp_session* session = (remote_rdp_session*)parameter;
	freerdp* instance = NULL;
	remote_rdp_status status = REMOTE_RDP_STATUS_OK;
	bool transport_connected = false;
	bool winsock_initialized = false;
	BOOL connect_result = FALSE;
	status_event_snapshot status_event;

	EnterCriticalSection(&session->control_lock);
	session->thread_id = GetCurrentThreadId();
	LeaveCriticalSection(&session->control_lock);
	bridge_clipboard_session_started(session->clipboard);

	{
		WSADATA winsock_data;
		if (WSAStartup(MAKEWORD(2, 2), &winsock_data) != 0)
		{
			status = REMOTE_RDP_STATUS_PLATFORM_FAILED;
			goto finish;
		}
		winsock_initialized = true;
	}

	if (session_is_cancelled(session))
	{
		status = REMOTE_RDP_STATUS_CANCELLED;
		goto finish;
	}

	instance = create_instance(session, &status);
	if (instance == NULL)
		goto finish;

	EnterCriticalSection(&session->control_lock);
	session->active_instance = instance;
	LeaveCriticalSection(&session->control_lock);

	if (session_is_cancelled(session))
	{
		status = REMOTE_RDP_STATUS_CANCELLED;
		goto finish;
	}

	connect_result = freerdp_connect(instance);
	clear_instance_credentials(instance);
	if (!connect_result)
	{
		remote_rdp_status runtime_status = REMOTE_RDP_STATUS_OK;

		EnterCriticalSection(&session->control_lock);
		runtime_status = session->runtime_status;
		LeaveCriticalSection(&session->control_lock);
		status = runtime_status != REMOTE_RDP_STATUS_OK ? runtime_status
		                                               : REMOTE_RDP_STATUS_FREERDP_FAILED;
		goto finish;
	}
	transport_connected = true;

	if (!commit_connected_status(session, &status_event))
	{
		status = REMOTE_RDP_STATUS_CANCELLED;
		goto finish;
	}

	emit_status_snapshot(session, &status_event);

	status = run_event_loop(session, instance);

finish:
	{
		const char* detail = NULL;

		if (instance != NULL && instance->context != NULL)
		{
			const uint32_t error = freerdp_get_last_error(instance->context);
			if (error != FREERDP_ERROR_SUCCESS)
			{
				detail = freerdp_get_last_error_string(error);
				EnterCriticalSection(&session->control_lock);
				if (session->freerdp_error == 0)
					session->freerdp_error = error;
				LeaveCriticalSection(&session->control_lock);
			}
		}

		if (commit_terminal_status(session, status, detail, &status_event))
			emit_status_snapshot(session, &status_event);
	}
	bridge_clipboard_session_finished(
	    session->clipboard,
	    status == REMOTE_RDP_STATUS_CANCELLED ? REMOTE_RDP_STATUS_CANCELLED
	                                         : REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE);

	if (instance != NULL)
	{
		detach_active_instance(session, instance);
		if (transport_connected)
			freerdp_disconnect(instance);
		if (instance->context != NULL && instance->context->gdi != NULL)
			gdi_free(instance);
		if (instance->context != NULL)
			freerdp_context_free(instance);
		freerdp_free(instance);
	}
	if (winsock_initialized)
		WSACleanup();

	frame_clear(session);
	return 0;
}

uint32_t remote_rdp_abi_version(void)
{
	return REMOTE_RDP_ABI_VERSION;
}

uint32_t remote_rdp_capabilities(void)
{
	return REMOTE_RDP_CAPABILITY_SESSION | REMOTE_RDP_CAPABILITY_FRAME |
	       REMOTE_RDP_CAPABILITY_INPUT | REMOTE_RDP_CAPABILITY_CERTIFICATE |
	       REMOTE_RDP_CAPABILITY_GATEWAY | REMOTE_RDP_CAPABILITY_CLIPBOARD;
}

int32_t remote_rdp_get_version_info(remote_rdp_version_info_v1* info, uint32_t info_size)
{
	int freerdp_major = 0;
	int freerdp_minor = 0;
	int freerdp_revision = 0;
	int winpr_major = 0;
	int winpr_minor = 0;
	int winpr_revision = 0;

	if (info == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (info_size < sizeof(*info))
		return REMOTE_RDP_STATUS_BUFFER_TOO_SMALL;

	memset(info, 0, sizeof(*info));

	freerdp_get_version(&freerdp_major, &freerdp_minor, &freerdp_revision);
	winpr_get_version(&winpr_major, &winpr_minor, &winpr_revision);

	info->size = (uint32_t)sizeof(*info);
	info->abi_version = REMOTE_RDP_ABI_VERSION;
	info->freerdp_major = (uint32_t)freerdp_major;
	info->freerdp_minor = (uint32_t)freerdp_minor;
	info->freerdp_revision = (uint32_t)freerdp_revision;
	info->winpr_major = (uint32_t)winpr_major;
	info->winpr_minor = (uint32_t)winpr_minor;
	info->winpr_revision = (uint32_t)winpr_revision;
	info->capabilities = remote_rdp_capabilities();
	copy_version_string(info->freerdp_version, sizeof(info->freerdp_version),
	                    freerdp_get_version_string());
	copy_version_string(info->winpr_version, sizeof(info->winpr_version),
	                    winpr_get_version_string());

	return REMOTE_RDP_STATUS_OK;
}

int32_t remote_rdp_session_create(const remote_rdp_session_config_v1* config,
                                  const remote_rdp_callbacks_v1* callbacks,
                                  remote_rdp_session** session_out)
{
	remote_rdp_session* session = NULL;
	int32_t status = REMOTE_RDP_STATUS_OK;

	if (session_out == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	*session_out = NULL;
	if (config == NULL || config->size < sizeof(*config))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (callbacks != NULL &&
	    (callbacks->size < sizeof(*callbacks) || callbacks->reserved != 0))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	status = validate_config(config);
	if (status != REMOTE_RDP_STATUS_OK)
		return status;

	session = (remote_rdp_session*)calloc(1, sizeof(*session));
	if (session == NULL)
		return REMOTE_RDP_STATUS_OUT_OF_MEMORY;

	InitializeCriticalSection(&session->control_lock);
	InitializeConditionVariable(&session->certificate_cv);
	InitializeSRWLock(&session->abort_lock);
	InitializeSRWLock(&session->frame_lock);
	InitializeSRWLock(&session->input_lock);
	InitializeSRWLock(&session->input_send_lock);
	session->runtime_status = REMOTE_RDP_STATUS_OK;
	session->cancel_reason = REMOTE_RDP_CANCEL_NONE;

	status = copy_config(config, &session->config);
	if (status != REMOTE_RDP_STATUS_OK)
		goto fail;
	if (callbacks != NULL)
	{
		session->callbacks.user = callbacks->user;
		session->callbacks.status = callbacks->status;
		session->callbacks.frame = callbacks->frame;
		session->callbacks.certificate = callbacks->certificate;
		session->callbacks.size = (uint32_t)sizeof(session->callbacks);
	}
	session->clipboard = bridge_clipboard_new();
	if (session->clipboard == NULL)
	{
		status = REMOTE_RDP_STATUS_OUT_OF_MEMORY;
		goto fail;
	}

	*session_out = session;
	return REMOTE_RDP_STATUS_OK;

fail:
	bridge_clipboard_free(session->clipboard);
	free_config(&session->config);
	DeleteCriticalSection(&session->control_lock);
	free(session);
	return status;
}

int32_t remote_rdp_session_start(remote_rdp_session* session)
{
	HANDLE thread = NULL;

	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&session->control_lock);
	if (session->callback_active &&
	    session->callback_thread_id == GetCurrentThreadId())
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_BLOCKED_IN_CALLBACK;
	}
	if (session->destroying)
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_INVALID_STATE;
	}
	if (session->started)
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_ALREADY_STARTED;
	}

	session->started = true;
	thread = CreateThread(NULL, 0, session_thread, session, 0, NULL);
	if (thread == NULL)
	{
		session->started = false;
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_THREAD_FAILED;
	}
	session->thread = thread;
	LeaveCriticalSection(&session->control_lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t remote_rdp_session_cancel(remote_rdp_session* session, uint32_t reason)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (reason != REMOTE_RDP_CANCEL_USER && reason != REMOTE_RDP_CANCEL_TIMEOUT &&
	    reason != REMOTE_RDP_CANCEL_SHUTDOWN)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&session->control_lock);
	if (!session->started)
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_NOT_STARTED;
	}
	if (!session->cancelled)
	{
		session->cancelled = true;
		session->cancel_reason = reason;
	}
	discard_queued_input(session);
	session->pending_certificate_request_id = 0;
	session->pending_certificate_resolved = false;
	WakeAllConditionVariable(&session->certificate_cv);
	LeaveCriticalSection(&session->control_lock);

	if (!abort_active_instance(session))
		return REMOTE_RDP_STATUS_PLATFORM_FAILED;
	return REMOTE_RDP_STATUS_OK;
}

int32_t remote_rdp_session_resolve_certificate(remote_rdp_session* session, uint64_t request_id,
                                               uint32_t decision)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (decision != REMOTE_RDP_CERTIFICATE_DENY &&
	    decision != REMOTE_RDP_CERTIFICATE_ACCEPT_STORE &&
	    decision != REMOTE_RDP_CERTIFICATE_ACCEPT_ONCE)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&session->control_lock);
	if (session->cancelled || session->destroying ||
	    session->pending_certificate_request_id == 0 ||
	    session->pending_certificate_request_id != request_id ||
	    session->pending_certificate_resolved)
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_CERTIFICATE_NOT_PENDING;
	}

	session->pending_certificate_decision = decision;
	session->pending_certificate_resolved = true;
	WakeAllConditionVariable(&session->certificate_cv);
	LeaveCriticalSection(&session->control_lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t remote_rdp_session_copy_frame(remote_rdp_session* session,
                                      const remote_rdp_rect_v1* rect, uint8_t* destination,
                                      size_t destination_size, uint32_t destination_stride)
{
	uint32_t x = 0;
	uint32_t y = 0;
	uint32_t width = 0;
	uint32_t height = 0;
	size_t required_size = 0;
	size_t row_bytes = 0;
	uint32_t row = 0;

	if (session == NULL || destination == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (rect != NULL)
	{
		if (rect->size < sizeof(*rect))
			return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
		if ((uint64_t)rect->x + rect->width > UINT32_MAX ||
		    (uint64_t)rect->y + rect->height > UINT32_MAX)
			return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
		x = rect->x;
		y = rect->y;
		width = rect->width;
		height = rect->height;
		if (width == 0 || height == 0)
			return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}

	AcquireSRWLockShared(&session->frame_lock);
	if (!session->frame_ready || session->frame == NULL)
	{
		ReleaseSRWLockShared(&session->frame_lock);
		return REMOTE_RDP_STATUS_NOT_CONNECTED;
	}
	if (rect == NULL)
	{
		x = 0;
		y = 0;
		width = session->frame_width;
		height = session->frame_height;
	}
	else if ((uint64_t)x + width > session->frame_width ||
	         (uint64_t)y + height > session->frame_height)
	{
		ReleaseSRWLockShared(&session->frame_lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}

	if (width > UINT32_MAX / 4u)
	{
		ReleaseSRWLockShared(&session->frame_lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	row_bytes = (size_t)width * 4u;
	if (destination_stride < row_bytes ||
	    session->frame_stride < (uint32_t)session->frame_width * 4u ||
	    height > SIZE_MAX / destination_stride)
	{
		ReleaseSRWLockShared(&session->frame_lock);
		return REMOTE_RDP_STATUS_BUFFER_TOO_SMALL;
	}

	required_size = (size_t)(height - 1u) * destination_stride + row_bytes;
	if (destination_size < required_size)
	{
		ReleaseSRWLockShared(&session->frame_lock);
		return REMOTE_RDP_STATUS_BUFFER_TOO_SMALL;
	}

	for (row = 0; row < height; row++)
	{
		const uint8_t* source =
		    session->frame + (size_t)(y + row) * session->frame_stride + (size_t)x * 4u;
		uint8_t* target = destination + (size_t)row * destination_stride;
		memcpy(target, source, row_bytes);
	}
	ReleaseSRWLockShared(&session->frame_lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t remote_rdp_session_queue_input(remote_rdp_session* session,
                                       const remote_rdp_input_event_v1* event)
{
	int32_t status = REMOTE_RDP_STATUS_OK;

	if (session == NULL || event == NULL || event->size < sizeof(*event) ||
	    !validate_input_event(event))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&session->control_lock);
	if (!session->connected || session->cancelled || session->destroying)
	{
		status = REMOTE_RDP_STATUS_NOT_CONNECTED;
		goto done;
	}

	if (input_event_has_position(event->type))
	{
		bool frame_ready = false;

		if (!current_frame_position_allowed(session, event, &frame_ready))
		{
			status = frame_ready ? REMOTE_RDP_STATUS_INVALID_ARGUMENT
			                     : REMOTE_RDP_STATUS_NOT_CONNECTED;
			goto done;
		}
	}

	AcquireSRWLockExclusive(&session->input_lock);
	if (session->input_count >= REMOTE_RDP_INPUT_QUEUE_CAPACITY)
		status = REMOTE_RDP_STATUS_QUEUE_FULL;
	else
	{
		session->input_queue[session->input_count] = *event;
		session->input_count++;
	}
	ReleaseSRWLockExclusive(&session->input_lock);

done:
	LeaveCriticalSection(&session->control_lock);
	return status;
}

int32_t remote_rdp_session_register_clipboard_callbacks(
    remote_rdp_session* session, const remote_rdp_clipboard_callbacks_v1* callbacks)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_register_callbacks(session->clipboard, callbacks);
}

int32_t remote_rdp_session_clipboard_get_generation(remote_rdp_session* session,
                                                    uint64_t* generation)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_get_generation(session->clipboard, generation);
}

int32_t remote_rdp_session_clipboard_publish_text(
    remote_rdp_session* session, const remote_rdp_utf8_slice_v1* text, uint64_t* revision)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_publish_text(session->clipboard, text, revision);
}

int32_t remote_rdp_session_clipboard_publish_files(
    remote_rdp_session* session, const remote_rdp_clipboard_publish_file_v1* files,
    uint32_t file_count, uint64_t* revision)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_publish_files(session->clipboard, files, file_count, revision);
}

int32_t remote_rdp_session_clipboard_request_remote_file(
    remote_rdp_session* session, const remote_rdp_clipboard_file_contents_request_v1* request)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_request_remote_file(session->clipboard, request);
}

int32_t remote_rdp_session_clipboard_respond_local_file(
    remote_rdp_session* session,
    const remote_rdp_clipboard_local_file_response_v1* response)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_respond_local_file(session->clipboard, response);
}

int32_t remote_rdp_session_clipboard_cancel_file_contents(
    remote_rdp_session* session, const remote_rdp_clipboard_cancel_v1* request)
{
	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	return bridge_clipboard_cancel_file_contents(session->clipboard, request);
}

int32_t remote_rdp_session_free(remote_rdp_session* session)
{
	HANDLE thread = NULL;
	DWORD wait_result = WAIT_OBJECT_0;

	if (session == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&session->control_lock);
	if (session->callback_active &&
	    session->callback_thread_id == GetCurrentThreadId())
	{
		LeaveCriticalSection(&session->control_lock);
		return REMOTE_RDP_STATUS_BLOCKED_IN_CALLBACK;
	}
	session->destroying = true;
	if (!session->cancelled)
	{
		session->cancelled = true;
		session->cancel_reason = REMOTE_RDP_CANCEL_SHUTDOWN;
	}
	discard_queued_input(session);
	session->pending_certificate_request_id = 0;
	session->pending_certificate_resolved = false;
	WakeAllConditionVariable(&session->certificate_cv);
	thread = session->thread;
	LeaveCriticalSection(&session->control_lock);

	if (!abort_active_instance(session))
		return REMOTE_RDP_STATUS_PLATFORM_FAILED;
	if (thread != NULL)
	{
		wait_result = WaitForSingleObject(thread, INFINITE);
		if (wait_result == WAIT_FAILED)
			return REMOTE_RDP_STATUS_PLATFORM_FAILED;
		CloseHandle(thread);
	}

	frame_clear(session);
	bridge_clipboard_free(session->clipboard);
	free_config(&session->config);
	DeleteCriticalSection(&session->control_lock);
	free(session);
	return REMOTE_RDP_STATUS_OK;
}
