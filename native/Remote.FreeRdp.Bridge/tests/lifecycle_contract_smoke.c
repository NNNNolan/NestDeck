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

typedef struct lifecycle_fake_instance
{
	rdpContext context;
	freerdp instance;
	uint8_t input_stub;
} lifecycle_fake_instance;

typedef struct lifecycle_status_record
{
	uint32_t states[8];
	int32_t statuses[8];
	uint32_t cancel_reasons[8];
	int count;
} lifecycle_status_record;

typedef struct lifecycle_certificate_context
{
	HANDLE presented;
} lifecycle_certificate_context;

typedef struct lifecycle_clipboard_state_capture
{
	size_t count;
	uint32_t state;
} lifecycle_clipboard_state_capture;

typedef struct lifecycle_backpressure_context
{
	remote_rdp_session* session;
	HANDLE send_entered;
	HANDLE release_send;
	HANDLE abort_entered;
	bool release_send_on_abort;
	volatile LONG sent_count;
	volatile LONG abort_count;
	volatile LONG sender_result;
	volatile LONG cancel_result;
	volatile LONG hook_error;
	bool cancelled_at_abort;
	bool destroying_at_abort;
	bool return_true_after_release;
	bool abort_result;
} lifecycle_backpressure_context;

static lifecycle_status_record g_lifecycle_status;
static lifecycle_backpressure_context* g_lifecycle_backpressure;

static void lifecycle_init_session(remote_rdp_session* session)
{
	memset(session, 0, sizeof(*session));
	InitializeCriticalSection(&session->control_lock);
	InitializeConditionVariable(&session->certificate_cv);
	InitializeSRWLock(&session->abort_lock);
	InitializeSRWLock(&session->frame_lock);
	InitializeSRWLock(&session->input_lock);
	InitializeSRWLock(&session->input_send_lock);
	session->runtime_status = REMOTE_RDP_STATUS_OK;
	session->cancel_reason = REMOTE_RDP_CANCEL_NONE;
}

static void lifecycle_dispose_session(remote_rdp_session* session)
{
	frame_clear(session);
	DeleteCriticalSection(&session->control_lock);
}

static void lifecycle_init_fake_instance(lifecycle_fake_instance* fake,
                                         remote_rdp_session* session)
{
	memset(fake, 0, sizeof(*fake));
	fake->context.input = (rdpInput*)&fake->input_stub;
	fake->instance.context = &fake->context;
	session->active_instance = &fake->instance;
}

static BOOL lifecycle_noop_abort(remote_rdp_session* session)
{
	(void)session;
	return TRUE;
}

static BOOL lifecycle_fail_abort(remote_rdp_session* session)
{
	(void)session;
	return FALSE;
}

static void lifecycle_clipboard_state_callback(void* user, uint32_t state)
{
	lifecycle_clipboard_state_capture* capture =
	    (lifecycle_clipboard_state_capture*)user;

	capture->count++;
	capture->state = state;
}

static remote_rdp_utf8_slice_v1 lifecycle_utf8_slice(const char* value)
{
	remote_rdp_utf8_slice_v1 slice;

	slice.data = (const uint8_t*)value;
	slice.length = strlen(value);
	return slice;
}

static remote_rdp_session_config_v1 lifecycle_api_config(void)
{
	remote_rdp_session_config_v1 config;

	memset(&config, 0, sizeof(config));
	config.size = (uint32_t)sizeof(config);
	config.desktop_width = 640;
	config.desktop_height = 480;
	config.use_nla = 0;
	config.port = 1;
	config.host = lifecycle_utf8_slice("127.0.0.1");
	config.username = lifecycle_utf8_slice("lifecycle-user");
	config.password = lifecycle_utf8_slice("lifecycle-password");
	return config;
}

static void lifecycle_status_callback(void* user,
                                      const remote_rdp_status_event_v1* event)
{
	lifecycle_status_record* record = (lifecycle_status_record*)user;

	if (record->count >= (int)(sizeof(record->states) / sizeof(record->states[0])))
		return;
	record->states[record->count] = event->state;
	record->statuses[record->count] = event->status;
	record->cancel_reasons[record->count] = event->cancel_reason;
	record->count++;
}

static int lifecycle_test_connected_and_terminal_snapshots(void)
{
	remote_rdp_session session;
	status_event_snapshot snapshot;

	lifecycle_init_session(&session);
	memset(&g_lifecycle_status, 0, sizeof(g_lifecycle_status));
	session.callbacks.status = lifecycle_status_callback;
	session.callbacks.user = &g_lifecycle_status;

	CHECK(commit_connected_status(&session, &snapshot),
	      "CONNECTED was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(g_lifecycle_status.count == 1 &&
	          g_lifecycle_status.states[0] == REMOTE_RDP_CONNECTION_CONNECTED &&
	          g_lifecycle_status.cancel_reasons[0] == REMOTE_RDP_CANCEL_NONE,
	      "CONNECTED snapshot does not match its commit point");

	EnterCriticalSection(&session.control_lock);
	session.cancelled = true;
	session.cancel_reason = REMOTE_RDP_CANCEL_USER;
	LeaveCriticalSection(&session.control_lock);

	CHECK(commit_terminal_status(&session, REMOTE_RDP_STATUS_OK, NULL, &snapshot),
	      "terminal status was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(g_lifecycle_status.count == 2 &&
	          g_lifecycle_status.states[1] == REMOTE_RDP_CONNECTION_CANCELLED &&
	          g_lifecycle_status.statuses[1] == REMOTE_RDP_STATUS_CANCELLED &&
	          g_lifecycle_status.cancel_reasons[1] == REMOTE_RDP_CANCEL_USER,
	      "terminal snapshot did not use the committed cancellation state");
	CHECK(!session.connected && session.terminal_emitted,
	      "terminal commit did not close the connected state");

	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_cancel_before_connected(void)
{
	remote_rdp_session session;
	status_event_snapshot snapshot;

	lifecycle_init_session(&session);
	memset(&g_lifecycle_status, 0, sizeof(g_lifecycle_status));
	session.callbacks.status = lifecycle_status_callback;
	session.callbacks.user = &g_lifecycle_status;
	session.cancelled = true;
	session.cancel_reason = REMOTE_RDP_CANCEL_TIMEOUT;

	CHECK(!commit_connected_status(&session, &snapshot),
	      "cancel before CONNECTED still committed CONNECTED");
	CHECK(commit_terminal_status(&session, REMOTE_RDP_STATUS_OK, NULL, &snapshot),
	      "cancel-only terminal status was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(g_lifecycle_status.count == 1 &&
	          g_lifecycle_status.states[0] == REMOTE_RDP_CONNECTION_CANCELLED &&
	          g_lifecycle_status.cancel_reasons[0] == REMOTE_RDP_CANCEL_TIMEOUT,
	      "cancel before CONNECTED produced the wrong callback sequence");

	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_preconnect_reasserts_abort(void)
{
	remote_rdp_session session;
	freerdp* instance = freerdp_new();
	bridge_context* bridge = NULL;
	status_event_snapshot snapshot;
	BOOL connect_result = TRUE;

	lifecycle_init_session(&session);
	memset(&g_lifecycle_status, 0, sizeof(g_lifecycle_status));
	session.callbacks.status = lifecycle_status_callback;
	session.callbacks.user = &g_lifecycle_status;
	session.cancelled = true;
	session.cancel_reason = REMOTE_RDP_CANCEL_USER;
	CHECK(instance != NULL, "preconnect test instance creation failed");
	instance->ContextSize = sizeof(bridge_context);
	CHECK(freerdp_context_new(instance) && instance->context != NULL,
	      "preconnect test context creation failed");
	bridge = (bridge_context*)instance->context;
	bridge->session = &session;
	instance->PreConnect = bridge_pre_connect;

	CHECK(!freerdp_shall_disconnect_context(instance->context),
	      "fresh FreeRDP context already had abort set");
	connect_result = freerdp_connect(instance);
	CHECK(!connect_result,
	      "freerdp_connect succeeded for a canceled session after abort reset");
	CHECK(freerdp_shall_disconnect_context(instance->context),
	      "preconnect did not restore abort during the real connect sequence");
	CHECK(commit_terminal_status(&session, REMOTE_RDP_STATUS_OK, NULL, &snapshot),
	      "preconnect cancellation terminal status was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(g_lifecycle_status.count == 1 &&
	          g_lifecycle_status.states[0] == REMOTE_RDP_CONNECTION_CANCELLED &&
	          g_lifecycle_status.statuses[0] == REMOTE_RDP_STATUS_CANCELLED &&
	          g_lifecycle_status.cancel_reasons[0] == REMOTE_RDP_CANCEL_USER,
	      "preconnect cancellation produced the wrong terminal status");

	freerdp_context_free(instance);
	freerdp_free(instance);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_preconnect_abort_failure(void)
{
	remote_rdp_session session;
	freerdp* instance = freerdp_new();
	bridge_context* bridge = NULL;
	BOOL result = TRUE;

	lifecycle_init_session(&session);
	session.cancelled = true;
	session.cancel_reason = REMOTE_RDP_CANCEL_USER;
	CHECK(instance != NULL, "preconnect failure test instance creation failed");
	instance->ContextSize = sizeof(bridge_context);
	CHECK(freerdp_context_new(instance) && instance->context != NULL,
	      "preconnect failure test context creation failed");
	bridge = (bridge_context*)instance->context;
	bridge->session = &session;
	instance->PreConnect = bridge_pre_connect;

	g_test_abort_instance = lifecycle_fail_abort;
	result = instance->PreConnect(instance);
	g_test_abort_instance = NULL;

	CHECK(!result, "preconnect succeeded after an abort failure");
	CHECK(session.runtime_status == REMOTE_RDP_STATUS_PLATFORM_FAILED,
	      "preconnect abort failure was not recorded");
	CHECK(session.cancelled && session.cancel_reason == REMOTE_RDP_CANCEL_USER,
	      "preconnect abort failure changed cancellation state");

	freerdp_context_free(instance);
	freerdp_free(instance);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_channel_callbacks_use_bridge_context(void)
{
	remote_rdp_session session;
	remote_rdp_clipboard_callbacks_v1 callbacks;
	lifecycle_clipboard_state_capture capture;
	CliprdrClientContext channel;
	ChannelConnectedEventArgs connected = WINPR_C_ARRAY_INIT;
	ChannelDisconnectedEventArgs disconnected = WINPR_C_ARRAY_INIT;
	freerdp* instance = freerdp_new();
	bridge_context* bridge = NULL;
	int connect_result = -1;
	int disconnect_result = -1;

	memset(&capture, 0, sizeof(capture));
	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.user = &capture;
	callbacks.state = lifecycle_clipboard_state_callback;
	lifecycle_init_session(&session);
	session.clipboard = bridge_clipboard_new();
	CHECK(session.clipboard != NULL, "channel callback clipboard creation failed");
	CHECK(bridge_clipboard_register_callbacks(session.clipboard, &callbacks) ==
	          REMOTE_RDP_STATUS_OK,
	      "channel callback clipboard registration failed");
	bridge_clipboard_session_started(session.clipboard);
	memset(&capture, 0, sizeof(capture));

	CHECK(instance != NULL, "channel callback instance creation failed");
	instance->ContextSize = sizeof(bridge_context);
	CHECK(freerdp_context_new(instance) && instance->context != NULL,
	      "channel callback context creation failed");
	bridge = (bridge_context*)instance->context;
	bridge->session = &session;
	instance->PreConnect = bridge_pre_connect;
	instance->PostDisconnect = bridge_post_disconnect;
	CHECK(instance->PreConnect(instance), "channel callback subscription failed");

	memset(&channel, 0, sizeof(channel));
	EventArgsInit(&connected, "freerdp");
	connected.name = CLIPRDR_SVC_CHANNEL_NAME;
	connected.pInterface = &channel;
	connect_result = PubSub_OnChannelConnected(instance->context->pubSub,
	                                           instance->context, &connected);
	CHECK(connect_result >= 0, "channel connected dispatch failed");
	CHECK(channel.custom == session.clipboard,
	      "channel connected callback did not resolve the bridge session");
	CHECK(channel.ServerCapabilities != NULL,
	      "channel connected callback did not install clipboard handlers");

	EventArgsInit(&disconnected, "freerdp");
	disconnected.name = CLIPRDR_SVC_CHANNEL_NAME;
	disconnected.pInterface = &channel;
	disconnect_result = PubSub_OnChannelDisconnected(instance->context->pubSub,
	                                                 instance->context, &disconnected);
	CHECK(disconnect_result >= 0, "channel disconnected dispatch failed");
	CHECK(channel.custom == NULL,
	      "channel disconnected callback did not release clipboard ownership");
	CHECK(capture.count == 1 &&
	          capture.state == REMOTE_RDP_CLIPBOARD_DISCONNECTED,
	      "channel disconnected callback did not mark the clipboard disconnected");

	instance->PostDisconnect(instance);
	freerdp_context_free(instance);
	freerdp_free(instance);
	bridge_clipboard_free(session.clipboard);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_queue_uses_actual_frame(void)
{
	remote_rdp_session session;
	remote_rdp_input_event_v1 event;

	lifecycle_init_session(&session);
	session.config.desktop_width = 1024;
	session.config.desktop_height = 768;
	session.connected = true;
	CHECK(frame_replace(&session, 2, 2, 8, false),
	      "frame allocation failed");

	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.type = REMOTE_RDP_INPUT_MOUSE;
	event.flags = PTR_FLAGS_MOVE;
	event.x = 1;
	event.y = 1;
	CHECK(remote_rdp_session_queue_input(&session, &event) == REMOTE_RDP_STATUS_OK,
	      "in-bounds actual-frame mouse input was rejected");
	event.x = 2;
	CHECK(remote_rdp_session_queue_input(&session, &event) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "configured dimensions overrode the actual frame bounds");

	CHECK(frame_replace(&session, 1, 1, 4, true),
	      "resized frame allocation failed");
	event.x = 1;
	CHECK(remote_rdp_session_queue_input(&session, &event) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "mouse input outside the resized frame was accepted");

	lifecycle_dispose_session(&session);
	return 0;
}

static bool lifecycle_record_input(void* user, const remote_rdp_input_event_v1* event)
{
	remote_rdp_input_event_v1* recorded = (remote_rdp_input_event_v1*)user;

	*recorded = *event;
	return true;
}

static bool lifecycle_count_input(void* user, const remote_rdp_input_event_v1* event)
{
	int* count = (int*)user;

	(void)event;
	(*count)++;
	return true;
}

static bool lifecycle_fail_input(void* user, const remote_rdp_input_event_v1* event)
{
	(void)user;
	(void)event;
	return false;
}

static int lifecycle_test_send_revalidates_frame(void)
{
	remote_rdp_session session;
	lifecycle_fake_instance fake;
	remote_rdp_input_event_v1 mouse;
	remote_rdp_input_event_v1 keyboard;
	remote_rdp_input_event_v1 recorded;
	remote_rdp_status status = REMOTE_RDP_STATUS_INTERNAL_ERROR;

	lifecycle_init_session(&session);
	lifecycle_init_fake_instance(&fake, &session);
	session.connected = true;
	CHECK(frame_replace(&session, 2, 2, 8, false),
	      "frame allocation failed");

	memset(&mouse, 0, sizeof(mouse));
	mouse.size = (uint32_t)sizeof(mouse);
	mouse.type = REMOTE_RDP_INPUT_MOUSE;
	mouse.flags = PTR_FLAGS_MOVE;
	mouse.x = 1;
	mouse.y = 1;
	CHECK(remote_rdp_session_queue_input(&session, &mouse) == REMOTE_RDP_STATUS_OK,
	      "mouse input was not queued");

	memset(&keyboard, 0, sizeof(keyboard));
	keyboard.size = (uint32_t)sizeof(keyboard);
	keyboard.type = REMOTE_RDP_INPUT_KEYBOARD;
	keyboard.code = 0x1e;
	CHECK(remote_rdp_session_queue_input(&session, &keyboard) == REMOTE_RDP_STATUS_OK,
	      "keyboard input was not queued");

	CHECK(frame_replace(&session, 1, 1, 4, true),
	      "frame shrink failed");
	memset(&recorded, 0, sizeof(recorded));
	g_test_input_send = lifecycle_record_input;
	g_test_input_send_user = &recorded;
	status = send_pending_input(&session);
	g_test_input_send = NULL;
	g_test_input_send_user = NULL;

	CHECK(status == REMOTE_RDP_STATUS_OK,
	      "send batch failed after a frame shrink");
	CHECK(recorded.type == REMOTE_RDP_INPUT_KEYBOARD,
	      "stale mouse input was sent after the frame shrank");
	CHECK(session.input_count == 0,
	      "sent batch remained in the input queue");

	lifecycle_dispose_session(&session);
	return 0;
}

static bool lifecycle_backpressure_input(void* user,
                                         const remote_rdp_input_event_v1* event)
{
	lifecycle_backpressure_context* context = (lifecycle_backpressure_context*)user;
	bool result = false;

	(void)event;
	InterlockedIncrement(&context->sent_count);
	SetEvent(context->send_entered);
	if (WaitForSingleObject(context->release_send, 10000) != WAIT_OBJECT_0)
	{
		InterlockedExchange(&context->hook_error, 1);
		return false;
	}
	result = context->return_true_after_release;
	return result;
}

static BOOL lifecycle_backpressure_abort(remote_rdp_session* session)
{
	lifecycle_backpressure_context* context = g_lifecycle_backpressure;

	if (context == NULL)
		return TRUE;

	InterlockedIncrement(&context->abort_count);
	EnterCriticalSection(&session->control_lock);
	context->cancelled_at_abort = session->cancelled;
	context->destroying_at_abort = session->destroying;
	LeaveCriticalSection(&session->control_lock);
	if (context->abort_entered != NULL)
		SetEvent(context->abort_entered);

	if (context->release_send_on_abort && context->abort_result)
		SetEvent(context->release_send);
	return context->abort_result ? TRUE : FALSE;
}

static DWORD WINAPI lifecycle_send_thread(LPVOID parameter)
{
	lifecycle_backpressure_context* context = (lifecycle_backpressure_context*)parameter;
	const remote_rdp_status status = send_pending_input(context->session);

	InterlockedExchange(&context->sender_result, (LONG)status);
	return 0;
}

static DWORD WINAPI lifecycle_cancel_thread(LPVOID parameter)
{
	lifecycle_backpressure_context* context = (lifecycle_backpressure_context*)parameter;
	const int32_t result =
	    remote_rdp_session_cancel(context->session, REMOTE_RDP_CANCEL_USER);

	InterlockedExchange(&context->cancel_result, (LONG)result);
	return 0;
}

static int lifecycle_test_inflight_cancel_stops_remaining(bool return_true_after_release)
{
	remote_rdp_session session;
	lifecycle_backpressure_context context;
	remote_rdp_input_event_v1 event;
	status_event_snapshot snapshot;
	freerdp* instance = freerdp_new();
	bridge_context* bridge = NULL;
	HANDLE sender = NULL;
	HANDLE canceller = NULL;

	memset(&context, 0, sizeof(context));
	lifecycle_init_session(&session);
	CHECK(instance != NULL, "cancel-backpressure instance creation failed");
	instance->ContextSize = sizeof(bridge_context);
	CHECK(freerdp_context_new(instance) && instance->context != NULL,
	      "cancel-backpressure context creation failed");
	bridge = (bridge_context*)instance->context;
	bridge->session = &session;
	session.started = true;
	session.connected = true;
	session.active_instance = instance;
	session.callbacks.status = lifecycle_status_callback;
	session.callbacks.user = &g_lifecycle_status;
	memset(&g_lifecycle_status, 0, sizeof(g_lifecycle_status));

	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.type = REMOTE_RDP_INPUT_KEYBOARD;
	session.input_queue[0] = event;
	session.input_queue[1] = event;
	session.input_count = 2;

	context.session = &session;
	context.send_entered = CreateEventW(NULL, TRUE, FALSE, NULL);
	context.release_send = CreateEventW(NULL, TRUE, FALSE, NULL);
	context.return_true_after_release = return_true_after_release;
	CHECK(context.send_entered != NULL && context.release_send != NULL,
	      "backpressure event creation failed");

	g_lifecycle_backpressure = &context;
	g_test_input_send = lifecycle_backpressure_input;
	g_test_input_send_user = &context;
	sender = CreateThread(NULL, 0, lifecycle_send_thread, &context, 0, NULL);
	CHECK(sender != NULL, "send thread creation failed");
	CHECK(WaitForSingleObject(context.send_entered, 5000) == WAIT_OBJECT_0,
	      "send thread did not enter backpressure");

	canceller = CreateThread(NULL, 0, lifecycle_cancel_thread, &context, 0, NULL);
	CHECK(canceller != NULL, "cancel thread creation failed");
	CHECK(WaitForSingleObject(canceller, 5000) == WAIT_OBJECT_0,
	      "cancel did not finish while the send was blocked");
	CHECK(freerdp_shall_disconnect_context(instance->context),
	      "cancel did not set the real FreeRDP abort event");
	CHECK(WaitForSingleObject(sender, 0) == WAIT_TIMEOUT,
	      "send completed while backpressure was still held");
	CHECK(InterlockedCompareExchange(&context.sent_count, 0, 0) == 1,
	      "an unintended number of input events entered the abortable send");
	CHECK(session.cancelled && session.cancel_reason == REMOTE_RDP_CANCEL_USER,
	      "cancel state was not committed before abort");
	SetEvent(context.release_send);
	CHECK(WaitForSingleObject(sender, 5000) == WAIT_OBJECT_0,
	      "send did not finish after abort");

	g_test_input_send = NULL;
	g_test_input_send_user = NULL;
	g_lifecycle_backpressure = NULL;
	CHECK(InterlockedCompareExchange(&context.hook_error, 0, 0) == 0,
	      "backpressure hook timed out");
	CHECK(InterlockedCompareExchange(&context.cancel_result, 0, 0) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel failed");
	CHECK(InterlockedCompareExchange(&context.sender_result, 0, 0) ==
	          REMOTE_RDP_STATUS_CANCELLED,
	      "cancel did not stop the batch after the in-flight dispatch ended");
	CHECK(session.runtime_status == REMOTE_RDP_STATUS_OK,
	      "completion after cancel committed a spurious runtime failure");
	CHECK(session.input_count == 0,
	      "aborted input remained queued");
	CHECK(session.cancelled && session.cancel_reason == REMOTE_RDP_CANCEL_USER,
	      "cancel state was lost");
	CHECK(send_pending_input(&session) == REMOTE_RDP_STATUS_CANCELLED,
	      "a new input batch was started after cancel");
	CHECK(InterlockedCompareExchange(&context.sent_count, 0, 0) == 1,
	      "canceled session forwarded a new input batch");
	CHECK(commit_terminal_status(&session, REMOTE_RDP_STATUS_OK, NULL, &snapshot),
	      "canceled terminal status was not committed");
	emit_status_snapshot(&session, &snapshot);
	CHECK(g_lifecycle_status.count == 1 &&
	          g_lifecycle_status.states[0] == REMOTE_RDP_CONNECTION_CANCELLED &&
	          g_lifecycle_status.statuses[0] == REMOTE_RDP_STATUS_CANCELLED &&
	          g_lifecycle_status.cancel_reasons[0] == REMOTE_RDP_CANCEL_USER,
	      "aborted send produced the wrong terminal status");

	CloseHandle(sender);
	CloseHandle(canceller);
	CloseHandle(context.send_entered);
	CloseHandle(context.release_send);
	session.active_instance = NULL;
	freerdp_context_free(instance);
	freerdp_free(instance);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_free_aborts_blocked_send(void)
{
	remote_rdp_session_config_v1 config = lifecycle_api_config();
	remote_rdp_session* session = NULL;
	lifecycle_fake_instance fake;
	lifecycle_backpressure_context context;
	remote_rdp_input_event_v1 event;
	HANDLE sender = NULL;
	int32_t free_result = REMOTE_RDP_STATUS_INTERNAL_ERROR;

	memset(&context, 0, sizeof(context));
	CHECK(remote_rdp_session_create(&config, NULL, &session) == REMOTE_RDP_STATUS_OK,
	      "free-backpressure session creation failed");
	lifecycle_init_fake_instance(&fake, session);

	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.type = REMOTE_RDP_INPUT_KEYBOARD;
	EnterCriticalSection(&session->control_lock);
	session->started = true;
	session->connected = true;
	session->input_queue[0] = event;
	session->input_count = 1;
	LeaveCriticalSection(&session->control_lock);

	context.session = session;
	context.send_entered = CreateEventW(NULL, TRUE, FALSE, NULL);
	context.release_send = CreateEventW(NULL, TRUE, FALSE, NULL);
	context.abort_entered = CreateEventW(NULL, TRUE, FALSE, NULL);
	context.release_send_on_abort = true;
	context.abort_result = false;
	CHECK(context.send_entered != NULL && context.release_send != NULL &&
	          context.abort_entered != NULL,
	      "free-backpressure event creation failed");

	g_lifecycle_backpressure = &context;
	g_test_input_send = lifecycle_backpressure_input;
	g_test_input_send_user = &context;
	g_test_abort_instance = lifecycle_backpressure_abort;
	sender = CreateThread(NULL, 0, lifecycle_send_thread, &context, 0, NULL);
	CHECK(sender != NULL, "free-backpressure send thread creation failed");
	CHECK(WaitForSingleObject(context.send_entered, 5000) == WAIT_OBJECT_0,
	      "send did not enter backpressure before free");
	EnterCriticalSection(&session->control_lock);
	session->thread = sender;
	LeaveCriticalSection(&session->control_lock);

	free_result = remote_rdp_session_free(session);
	CHECK(free_result == REMOTE_RDP_STATUS_PLATFORM_FAILED,
	      "free reported success after an abort failure");
	CHECK(InterlockedCompareExchange(&context.abort_count, 0, 0) == 1,
	      "free did not attempt abort");
	CHECK(session->destroying && session->cancelled,
	      "free did not commit shutdown before the failed abort");
	CHECK(WaitForSingleObject(sender, 0) == WAIT_TIMEOUT,
	      "free joined or released the thread after an abort failure");

	context.abort_result = true;
	free_result = remote_rdp_session_free(session);
	g_test_input_send = NULL;
	g_test_input_send_user = NULL;
	g_test_abort_instance = NULL;
	g_lifecycle_backpressure = NULL;

	CHECK(free_result == REMOTE_RDP_STATUS_OK,
	      "free retry did not complete after a successful abort");
	CHECK(InterlockedCompareExchange(&context.hook_error, 0, 0) == 0,
	      "free-backpressure hook timed out");
	CHECK(InterlockedCompareExchange(&context.abort_count, 0, 0) == 2,
	      "free did not retry abort");
	CHECK(context.cancelled_at_abort && context.destroying_at_abort,
	      "free did not commit shutdown before abort");
	CHECK(InterlockedCompareExchange(&context.sender_result, 0, 0) ==
	          REMOTE_RDP_STATUS_CANCELLED,
	      "free reported an aborted send as a runtime failure");
	CHECK(InterlockedCompareExchange(&context.sent_count, 0, 0) == 1,
	      "free-backpressure send forwarded an unintended number of events");

	CloseHandle(context.send_entered);
	CloseHandle(context.release_send);
	CloseHandle(context.abort_entered);
	return 0;
}

static int lifecycle_test_cancel_discards_queue(void)
{
	remote_rdp_session session;
	lifecycle_fake_instance fake;
	remote_rdp_input_event_v1 event;
	int recorded = 0;

	lifecycle_init_session(&session);
	lifecycle_init_fake_instance(&fake, &session);
	session.started = true;
	session.connected = true;
	CHECK(frame_replace(&session, 2, 2, 8, false),
	      "frame allocation failed");

	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.type = REMOTE_RDP_INPUT_KEYBOARD;
	session.input_queue[0] = event;
	session.input_count = 1;

	g_test_abort_instance = lifecycle_noop_abort;
	CHECK(remote_rdp_session_cancel(&session, REMOTE_RDP_CANCEL_TIMEOUT) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel failed");
	g_test_abort_instance = NULL;
	CHECK(session.input_count == 0,
	      "cancel did not discard queued input");

	g_test_input_send = lifecycle_count_input;
	g_test_input_send_user = &recorded;
	CHECK(send_pending_input(&session) == REMOTE_RDP_STATUS_CANCELLED,
	      "send after cancel did not report cancellation");
	g_test_input_send = NULL;
	g_test_input_send_user = NULL;
	CHECK(recorded == 0,
	      "canceled session still sent an old batch");

	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_cancel_abort_failure_preserves_session(void)
{
	remote_rdp_session session;
	lifecycle_fake_instance fake;
	lifecycle_backpressure_context context;

	lifecycle_init_session(&session);
	lifecycle_init_fake_instance(&fake, &session);
	session.started = true;
	memset(&context, 0, sizeof(context));
	context.session = &session;
	context.abort_result = false;
	g_lifecycle_backpressure = &context;
	g_test_abort_instance = lifecycle_backpressure_abort;

	CHECK(remote_rdp_session_cancel(&session, REMOTE_RDP_CANCEL_TIMEOUT) ==
	          REMOTE_RDP_STATUS_PLATFORM_FAILED,
	      "cancel reported success after an abort failure");
	CHECK(InterlockedCompareExchange(&context.abort_count, 0, 0) == 1,
	      "cancel did not attempt abort");
	CHECK(session.cancelled && session.cancel_reason == REMOTE_RDP_CANCEL_TIMEOUT,
	      "cancel did not commit its state before abort");
	CHECK(session.started && session.active_instance == &fake.instance,
	      "cancel released live resources after an abort failure");

	context.abort_result = true;
	CHECK(remote_rdp_session_cancel(&session, REMOTE_RDP_CANCEL_TIMEOUT) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel retry did not succeed after a successful abort");
	CHECK(InterlockedCompareExchange(&context.abort_count, 0, 0) == 2,
	      "cancel did not retry abort");

	g_test_abort_instance = NULL;
	g_lifecycle_backpressure = NULL;
	session.active_instance = NULL;
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_send_failure_without_cancel_sets_freerdp_failed(void)
{
	remote_rdp_session session;
	lifecycle_fake_instance fake;
	remote_rdp_input_event_v1 event;
	remote_rdp_status status = REMOTE_RDP_STATUS_INTERNAL_ERROR;

	lifecycle_init_session(&session);
	lifecycle_init_fake_instance(&fake, &session);
	session.connected = true;
	memset(&event, 0, sizeof(event));
	event.size = (uint32_t)sizeof(event);
	event.type = REMOTE_RDP_INPUT_KEYBOARD;
	session.input_queue[0] = event;
	session.input_count = 1;

	g_test_input_send = lifecycle_fail_input;
	g_test_input_send_user = NULL;
	status = send_pending_input(&session);
	g_test_input_send = NULL;

	CHECK(status == REMOTE_RDP_STATUS_FREERDP_FAILED,
	      "a real uncanceled send failure was not reported");
	CHECK(session.runtime_status == REMOTE_RDP_STATUS_FREERDP_FAILED,
	      "a real uncanceled send failure was not committed");
	CHECK(!session.cancelled && !session.destroying,
	      "an uncanceled send failure changed lifecycle state");
	CHECK(session.input_count == 0,
	      "failed send did not discard queued input");

	lifecycle_dispose_session(&session);
	return 0;
}

static void lifecycle_certificate_callback(
    void* user, const remote_rdp_certificate_request_v1* request)
{
	lifecycle_certificate_context* context = (lifecycle_certificate_context*)user;

	(void)request;
	SetEvent(context->presented);
}

typedef struct lifecycle_certificate_worker
{
	remote_rdp_session* session;
	uint32_t result;
} lifecycle_certificate_worker;

static DWORD WINAPI lifecycle_certificate_worker_thread(LPVOID parameter)
{
	static const uint8_t certificate[] = "-----BEGIN CERTIFICATE-----\r\n";
	lifecycle_certificate_worker* worker = (lifecycle_certificate_worker*)parameter;

	worker->result = request_certificate(
	    worker->session, REMOTE_RDP_CERTIFICATE_UNKNOWN, "server.example.test", 3389,
	    certificate, sizeof(certificate) - 1u, REMOTE_RDP_CERTIFICATE_FLAG_PEM);
	return 0;
}

static BOOL lifecycle_fail_wait(CONDITION_VARIABLE* condition, CRITICAL_SECTION* lock,
                                DWORD milliseconds)
{
	(void)condition;
	(void)lock;
	(void)milliseconds;
	SetLastError(ERROR_INVALID_HANDLE);
	return FALSE;
}

static int lifecycle_test_certificate_wait_failure(void)
{
	remote_rdp_session session;
	lifecycle_certificate_context certificate_context;
	uint32_t result = 0;
	static const uint8_t certificate[] = "-----BEGIN CERTIFICATE-----\r\n";

	lifecycle_init_session(&session);
	memset(&certificate_context, 0, sizeof(certificate_context));
	certificate_context.presented = CreateEventW(NULL, TRUE, FALSE, NULL);
	CHECK(certificate_context.presented != NULL,
	      "certificate event creation failed");
	session.callbacks.certificate = lifecycle_certificate_callback;
	session.callbacks.user = &certificate_context;

	g_test_wait_condition = lifecycle_fail_wait;
	result = request_certificate(&session, REMOTE_RDP_CERTIFICATE_UNKNOWN,
	                             "server.example.test", 3389, certificate,
	                             sizeof(certificate) - 1u,
	                             REMOTE_RDP_CERTIFICATE_FLAG_PEM);
	g_test_wait_condition = NULL;

	CHECK(result == REMOTE_RDP_CERTIFICATE_DENY,
	      "condition-variable failure did not deny the certificate");
	CHECK(session.runtime_status == REMOTE_RDP_STATUS_PLATFORM_FAILED,
	      "condition-variable failure was not exposed");
	CHECK(session.pending_certificate_request_id == 0,
	      "condition-variable failure left a pending certificate request");

	CloseHandle(certificate_context.presented);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_certificate_cancel(void)
{
	remote_rdp_session session;
	lifecycle_certificate_context certificate_context;
	lifecycle_certificate_worker worker;
	HANDLE thread = NULL;

	lifecycle_init_session(&session);
	memset(&certificate_context, 0, sizeof(certificate_context));
	memset(&worker, 0, sizeof(worker));
	certificate_context.presented = CreateEventW(NULL, TRUE, FALSE, NULL);
	CHECK(certificate_context.presented != NULL,
	      "certificate event creation failed");
	session.started = true;
	session.callbacks.certificate = lifecycle_certificate_callback;
	session.callbacks.user = &certificate_context;
	worker.session = &session;

	thread = CreateThread(NULL, 0, lifecycle_certificate_worker_thread, &worker, 0,
	                      NULL);
	CHECK(thread != NULL, "certificate worker creation failed");
	CHECK(WaitForSingleObject(certificate_context.presented, 5000) == WAIT_OBJECT_0,
	      "certificate callback was not presented");
	CHECK(remote_rdp_session_cancel(&session, REMOTE_RDP_CANCEL_USER) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel failed while a certificate was pending");
	CHECK(WaitForSingleObject(thread, 5000) == WAIT_OBJECT_0,
	      "certificate worker did not exit after cancel");
	CHECK(worker.result == REMOTE_RDP_CERTIFICATE_DENY,
	      "cancel did not deny the pending certificate");

	CloseHandle(thread);
	CloseHandle(certificate_context.presented);
	lifecycle_dispose_session(&session);
	return 0;
}

static int lifecycle_test_certificate_free(void)
{
	remote_rdp_session_config_v1 config = lifecycle_api_config();
	remote_rdp_callbacks_v1 callbacks;
	remote_rdp_session* session = NULL;
	lifecycle_certificate_context certificate_context;
	lifecycle_certificate_worker worker;
	HANDLE thread = NULL;

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.certificate = lifecycle_certificate_callback;
	memset(&certificate_context, 0, sizeof(certificate_context));
	memset(&worker, 0, sizeof(worker));
	certificate_context.presented = CreateEventW(NULL, TRUE, FALSE, NULL);
	CHECK(certificate_context.presented != NULL,
	      "certificate event creation failed");
	callbacks.user = &certificate_context;
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) ==
	          REMOTE_RDP_STATUS_OK,
	      "certificate free session creation failed");

	worker.session = session;
	EnterCriticalSection(&session->control_lock);
	session->started = true;
	LeaveCriticalSection(&session->control_lock);
	thread = CreateThread(NULL, 0, lifecycle_certificate_worker_thread, &worker, 0,
	                      NULL);
	CHECK(thread != NULL, "certificate worker creation failed");
	EnterCriticalSection(&session->control_lock);
	session->thread = thread;
	LeaveCriticalSection(&session->control_lock);
	CHECK(WaitForSingleObject(certificate_context.presented, 5000) == WAIT_OBJECT_0,
	      "certificate callback was not presented before free");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK,
	      "free failed while a certificate was pending");
	CHECK(worker.result == REMOTE_RDP_CERTIFICATE_DENY,
	      "free did not deny the pending certificate");

	CloseHandle(certificate_context.presented);
	return 0;
}

int main(void)
{
	if (lifecycle_test_connected_and_terminal_snapshots() != 0)
		return 1;
	if (lifecycle_test_cancel_before_connected() != 0)
		return 1;
	if (lifecycle_test_preconnect_reasserts_abort() != 0)
		return 1;
	if (lifecycle_test_preconnect_abort_failure() != 0)
		return 1;
	if (lifecycle_test_channel_callbacks_use_bridge_context() != 0)
		return 1;
	if (lifecycle_test_queue_uses_actual_frame() != 0)
		return 1;
	if (lifecycle_test_send_revalidates_frame() != 0)
		return 1;
	if (lifecycle_test_send_failure_without_cancel_sets_freerdp_failed() != 0)
		return 1;
	if (lifecycle_test_inflight_cancel_stops_remaining(false) != 0)
		return 1;
	if (lifecycle_test_inflight_cancel_stops_remaining(true) != 0)
		return 1;
	if (lifecycle_test_free_aborts_blocked_send() != 0)
		return 1;
	if (lifecycle_test_cancel_abort_failure_preserves_session() != 0)
		return 1;
	if (lifecycle_test_cancel_discards_queue() != 0)
		return 1;
	if (lifecycle_test_certificate_wait_failure() != 0)
		return 1;
	if (lifecycle_test_certificate_cancel() != 0)
		return 1;
	if (lifecycle_test_certificate_free() != 0)
		return 1;

	printf("result=pass\n");
	return 0;
}
