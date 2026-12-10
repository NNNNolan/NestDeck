#pragma once

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32) && defined(REMOTE_RDP_BRIDGE_EXPORTS)
#define REMOTE_RDP_BRIDGE_API __declspec(dllexport)
#elif defined(_WIN32) && defined(REMOTE_RDP_BRIDGE_IMPORTS)
#define REMOTE_RDP_BRIDGE_API __declspec(dllimport)
#else
#define REMOTE_RDP_BRIDGE_API
#endif

#if defined(__cplusplus)
extern "C"
{
#endif

#define REMOTE_RDP_ABI_VERSION 1u
#define REMOTE_RDP_CAPABILITY_SESSION 0x00000001u
#define REMOTE_RDP_CAPABILITY_FRAME 0x00000002u
#define REMOTE_RDP_CAPABILITY_INPUT 0x00000004u
#define REMOTE_RDP_CAPABILITY_CERTIFICATE 0x00000008u
#define REMOTE_RDP_CAPABILITY_RESIZE 0x00000010u
#define REMOTE_RDP_CAPABILITY_GATEWAY 0x00000020u
#define REMOTE_RDP_CAPABILITY_CLIPBOARD 0x00000040u

typedef enum remote_rdp_status
{
	REMOTE_RDP_STATUS_OK = 0,
	REMOTE_RDP_STATUS_INVALID_ARGUMENT = 1,
	REMOTE_RDP_STATUS_BUFFER_TOO_SMALL = 2,
	REMOTE_RDP_STATUS_OUT_OF_MEMORY = 3,
	REMOTE_RDP_STATUS_THREAD_FAILED = 4,
	REMOTE_RDP_STATUS_ALREADY_STARTED = 5,
	REMOTE_RDP_STATUS_NOT_STARTED = 6,
	REMOTE_RDP_STATUS_NOT_CONNECTED = 7,
	REMOTE_RDP_STATUS_QUEUE_FULL = 8,
	REMOTE_RDP_STATUS_INVALID_STATE = 9,
	REMOTE_RDP_STATUS_CERTIFICATE_NOT_PENDING = 10,
	REMOTE_RDP_STATUS_BLOCKED_IN_CALLBACK = 11,
	REMOTE_RDP_STATUS_FREERDP_FAILED = 12,
	REMOTE_RDP_STATUS_GDI_FAILED = 13,
	REMOTE_RDP_STATUS_PLATFORM_FAILED = 14,
	REMOTE_RDP_STATUS_INTERNAL_ERROR = 15,
	REMOTE_RDP_STATUS_CANCELLED = 16,
	REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE = 17,
	REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE = 18,
	REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED = 19,
	REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION = 20,
	REMOTE_RDP_STATUS_CLIPBOARD_FILE_TOO_LARGE = 21,
	REMOTE_RDP_STATUS_CLIPBOARD_REQUEST_LIMIT = 22
} remote_rdp_status;

typedef enum remote_rdp_connection_state
{
	REMOTE_RDP_CONNECTION_CONNECTED = 1,
	REMOTE_RDP_CONNECTION_DISCONNECTED = 2,
	REMOTE_RDP_CONNECTION_FAILED = 3,
	REMOTE_RDP_CONNECTION_CANCELLED = 4
} remote_rdp_connection_state;

typedef enum remote_rdp_cancel_reason
{
	REMOTE_RDP_CANCEL_NONE = 0,
	REMOTE_RDP_CANCEL_USER = 1,
	REMOTE_RDP_CANCEL_TIMEOUT = 2,
	REMOTE_RDP_CANCEL_SHUTDOWN = 3
} remote_rdp_cancel_reason;

typedef enum remote_rdp_certificate_kind
{
	REMOTE_RDP_CERTIFICATE_UNKNOWN = 1,
	REMOTE_RDP_CERTIFICATE_CHANGED = 2
} remote_rdp_certificate_kind;

#define REMOTE_RDP_CERTIFICATE_FLAG_LEGACY 0x00000001u
#define REMOTE_RDP_CERTIFICATE_FLAG_GATEWAY 0x00000002u
#define REMOTE_RDP_CERTIFICATE_FLAG_REDIRECT 0x00000004u
#define REMOTE_RDP_CERTIFICATE_FLAG_MISMATCH 0x00000008u
#define REMOTE_RDP_CERTIFICATE_FLAG_HTTP 0x00000010u
#define REMOTE_RDP_CERTIFICATE_FLAG_CHANGED 0x00000020u
#define REMOTE_RDP_CERTIFICATE_FLAG_MATCH_LEGACY_SHA1 0x00000040u
#define REMOTE_RDP_CERTIFICATE_FLAG_PEM 0x00000080u

typedef enum remote_rdp_certificate_decision
{
	REMOTE_RDP_CERTIFICATE_DENY = 0,
	REMOTE_RDP_CERTIFICATE_ACCEPT_STORE = 1,
	REMOTE_RDP_CERTIFICATE_ACCEPT_ONCE = 2
} remote_rdp_certificate_decision;

typedef enum remote_rdp_pixel_format
{
	REMOTE_RDP_PIXEL_FORMAT_BGRA32 = 1
} remote_rdp_pixel_format;

typedef enum remote_rdp_input_type
{
	REMOTE_RDP_INPUT_KEYBOARD = 1,
	REMOTE_RDP_INPUT_UNICODE = 2,
	REMOTE_RDP_INPUT_MOUSE = 3,
	REMOTE_RDP_INPUT_EXTENDED_MOUSE = 4,
	REMOTE_RDP_INPUT_FOCUS_IN = 5,
	REMOTE_RDP_INPUT_SYNCHRONIZE = 6
} remote_rdp_input_type;

typedef enum remote_rdp_clipboard_state
{
	REMOTE_RDP_CLIPBOARD_UNAVAILABLE = 0,
	REMOTE_RDP_CLIPBOARD_READY = 1,
	REMOTE_RDP_CLIPBOARD_DISCONNECTED = 2
} remote_rdp_clipboard_state;

#define REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY 0x00000001u
#define REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN 0x00000002u
#define REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE 0x00000001u
#define REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE 0x00000002u
#define REMOTE_RDP_CLIPBOARD_CANCEL_ALL 0x00000001u

#define REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES (16u * 1024u * 1024u)
#define REMOTE_RDP_CLIPBOARD_MAX_FILE_COUNT 1024u
#define REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS 260u
#define REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES (4u * 1024u * 1024u)
#define REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT 64u
#define REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES UINT64_C(0x7FFFFFFF)

typedef struct remote_rdp_utf8_slice_v1
{
	const uint8_t* data;
	size_t length;
} remote_rdp_utf8_slice_v1;

typedef struct remote_rdp_session_config_v1
{
	uint32_t size;
	uint32_t desktop_width;
	uint32_t desktop_height;
	uint32_t use_nla;
	uint16_t port;
	uint16_t gateway_port;
	uint32_t reserved;
	remote_rdp_utf8_slice_v1 host;
	remote_rdp_utf8_slice_v1 username;
	remote_rdp_utf8_slice_v1 password;
	remote_rdp_utf8_slice_v1 domain;
	remote_rdp_utf8_slice_v1 gateway_host;
	remote_rdp_utf8_slice_v1 gateway_username;
	remote_rdp_utf8_slice_v1 gateway_password;
	remote_rdp_utf8_slice_v1 gateway_domain;
} remote_rdp_session_config_v1;

typedef struct remote_rdp_status_event_v1
{
	uint32_t size;
	uint32_t state;
	uint32_t cancel_reason;
	uint32_t freerdp_error;
	int32_t status;
	uint32_t logon_error_info;
	uint32_t logon_error_type;
	const char* freerdp_error_name;
	const char* freerdp_error_category;
	const char* detail;
} remote_rdp_status_event_v1;

typedef struct remote_rdp_frame_info_v1
{
	uint32_t size;
	uint32_t width;
	uint32_t height;
	uint32_t stride;
	uint32_t format;
	uint32_t dirty_x;
	uint32_t dirty_y;
	uint32_t dirty_width;
	uint32_t dirty_height;
	uint64_t generation;
	uint64_t serial;
} remote_rdp_frame_info_v1;

typedef struct remote_rdp_rect_v1
{
	uint32_t size;
	uint32_t x;
	uint32_t y;
	uint32_t width;
	uint32_t height;
} remote_rdp_rect_v1;

typedef struct remote_rdp_input_event_v1
{
	uint32_t size;
	uint32_t type;
	uint32_t flags;
	uint32_t code;
	uint32_t x;
	uint32_t y;
} remote_rdp_input_event_v1;

typedef struct remote_rdp_certificate_request_v1
{
	uint32_t size;
	uint32_t kind;
	uint32_t flags;
	uint16_t port;
	uint16_t reserved;
	uint64_t request_id;
	const char* host;
	const uint8_t* certificate_data;
	size_t certificate_length;
} remote_rdp_certificate_request_v1;

typedef struct remote_rdp_clipboard_file_v1
{
	uint32_t size;
	uint32_t flags;
	uint32_t list_index;
	uint32_t reserved;
	uint64_t file_size;
	const uint8_t* name;
	size_t name_length;
} remote_rdp_clipboard_file_v1;

typedef struct remote_rdp_clipboard_publish_file_v1
{
	uint32_t size;
	uint32_t flags;
	uint64_t file_size;
	const uint8_t* name;
	size_t name_length;
} remote_rdp_clipboard_publish_file_v1;

typedef struct remote_rdp_clipboard_file_contents_request_v1
{
	uint32_t size;
	uint32_t flags;
	uint32_t stream_id;
	uint32_t list_index;
	uint64_t generation;
	uint64_t offset;
	uint32_t length;
	uint32_t reserved;
} remote_rdp_clipboard_file_contents_request_v1;

typedef struct remote_rdp_clipboard_local_file_response_v1
{
	uint32_t size;
	int32_t status;
	uint64_t generation;
	uint32_t stream_id;
	uint32_t reserved;
	uint64_t file_size;
	const uint8_t* data;
	size_t data_length;
} remote_rdp_clipboard_local_file_response_v1;

typedef struct remote_rdp_clipboard_remote_file_chunk_v1
{
	uint32_t size;
	int32_t status;
	uint64_t generation;
	uint32_t stream_id;
	uint32_t list_index;
	uint64_t offset;
	uint64_t file_size;
	const uint8_t* data;
	size_t data_length;
} remote_rdp_clipboard_remote_file_chunk_v1;

typedef struct remote_rdp_clipboard_cancel_v1
{
	uint32_t size;
	uint32_t flags;
	uint64_t generation;
	uint32_t stream_id;
	uint32_t reserved;
} remote_rdp_clipboard_cancel_v1;

typedef struct remote_rdp_session remote_rdp_session;

typedef void (*remote_rdp_status_callback_v1)(void* user,
                                               const remote_rdp_status_event_v1* event);
typedef void (*remote_rdp_frame_callback_v1)(void* user,
                                              const remote_rdp_frame_info_v1* frame);
typedef void (*remote_rdp_certificate_callback_v1)(
    void* user, const remote_rdp_certificate_request_v1* request);

typedef struct remote_rdp_callbacks_v1
{
	uint32_t size;
	uint32_t reserved;
	void* user;
	remote_rdp_status_callback_v1 status;
	remote_rdp_frame_callback_v1 frame;
	remote_rdp_certificate_callback_v1 certificate;
} remote_rdp_callbacks_v1;

typedef void (*remote_rdp_clipboard_state_callback_v1)(void* user, uint32_t state);
typedef void (*remote_rdp_clipboard_publication_callback_v1)(void* user, uint64_t revision,
                                                              int32_t status);
typedef void (*remote_rdp_clipboard_text_callback_v1)(void* user, uint64_t generation,
                                                       const uint8_t* utf8_text,
                                                       size_t utf8_length, int32_t status);
typedef void (*remote_rdp_clipboard_files_callback_v1)(
    void* user, uint64_t generation, const remote_rdp_clipboard_file_v1* files,
    uint32_t file_count, int32_t status);
typedef void (*remote_rdp_clipboard_local_file_request_callback_v1)(
    void* user, const remote_rdp_clipboard_file_contents_request_v1* request);
typedef void (*remote_rdp_clipboard_remote_file_contents_callback_v1)(
    void* user, const remote_rdp_clipboard_remote_file_chunk_v1* chunk);

typedef struct remote_rdp_clipboard_callbacks_v1
{
	uint32_t size;
	uint32_t reserved;
	void* user;
	remote_rdp_clipboard_state_callback_v1 state;
	remote_rdp_clipboard_publication_callback_v1 publication;
	remote_rdp_clipboard_text_callback_v1 text;
	remote_rdp_clipboard_files_callback_v1 files;
	remote_rdp_clipboard_local_file_request_callback_v1 local_file_request;
	remote_rdp_clipboard_remote_file_contents_callback_v1 remote_file_contents;
} remote_rdp_clipboard_callbacks_v1;

typedef struct remote_rdp_version_info_v1
{
	uint32_t size;
	uint32_t abi_version;
	uint32_t freerdp_major;
	uint32_t freerdp_minor;
	uint32_t freerdp_revision;
	uint32_t winpr_major;
	uint32_t winpr_minor;
	uint32_t winpr_revision;
	uint32_t capabilities;
	uint32_t reserved;
	char freerdp_version[32];
	char winpr_version[32];
} remote_rdp_version_info_v1;

REMOTE_RDP_BRIDGE_API uint32_t remote_rdp_abi_version(void);
REMOTE_RDP_BRIDGE_API uint32_t remote_rdp_capabilities(void);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_get_version_info(remote_rdp_version_info_v1* info,
                                                          uint32_t info_size);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_create(
    const remote_rdp_session_config_v1* config, const remote_rdp_callbacks_v1* callbacks,
    remote_rdp_session** session);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_start(remote_rdp_session* session);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_cancel(remote_rdp_session* session,
                                                        uint32_t reason);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_resolve_certificate(
    remote_rdp_session* session, uint64_t request_id, uint32_t decision);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_copy_frame(
    remote_rdp_session* session, const remote_rdp_rect_v1* rect, uint8_t* destination,
    size_t destination_size, uint32_t destination_stride);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_queue_input(
    remote_rdp_session* session, const remote_rdp_input_event_v1* event);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_register_clipboard_callbacks(
    remote_rdp_session* session, const remote_rdp_clipboard_callbacks_v1* callbacks);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_get_generation(
    remote_rdp_session* session, uint64_t* generation);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_publish_text(
    remote_rdp_session* session, const remote_rdp_utf8_slice_v1* text, uint64_t* revision);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_publish_files(
    remote_rdp_session* session, const remote_rdp_clipboard_publish_file_v1* files,
    uint32_t file_count, uint64_t* revision);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_request_remote_file(
    remote_rdp_session* session, const remote_rdp_clipboard_file_contents_request_v1* request);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_respond_local_file(
    remote_rdp_session* session,
    const remote_rdp_clipboard_local_file_response_v1* response);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_clipboard_cancel_file_contents(
    remote_rdp_session* session, const remote_rdp_clipboard_cancel_v1* request);
REMOTE_RDP_BRIDGE_API int32_t remote_rdp_session_free(remote_rdp_session* session);

#if defined(__cplusplus)
}
#endif
