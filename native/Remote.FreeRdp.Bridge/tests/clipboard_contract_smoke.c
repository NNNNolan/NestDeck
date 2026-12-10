#include "remote_rdp_bridge.h"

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

static void on_state(void* user, uint32_t state)
{
	(void)user;
	(void)state;
}

static void on_publication(void* user, uint64_t revision, int32_t status)
{
	(void)user;
	(void)revision;
	(void)status;
}

static void on_text(void* user, uint64_t generation, const uint8_t* utf8_text,
                    size_t utf8_length, int32_t status)
{
	(void)user;
	(void)generation;
	(void)utf8_text;
	(void)utf8_length;
	(void)status;
}

static void on_files(void* user, uint64_t generation,
                     const remote_rdp_clipboard_file_v1* files, uint32_t file_count,
                     int32_t status)
{
	(void)user;
	(void)generation;
	(void)files;
	(void)file_count;
	(void)status;
}

static void on_local_file_request(
    void* user, const remote_rdp_clipboard_file_contents_request_v1* request)
{
	(void)user;
	(void)request;
}

static void on_remote_file(void* user,
                           const remote_rdp_clipboard_remote_file_chunk_v1* chunk)
{
	(void)user;
	(void)chunk;
}

static remote_rdp_utf8_slice_v1 slice(const char* value, size_t length)
{
	remote_rdp_utf8_slice_v1 result;

	result.data = (const uint8_t*)value;
	result.length = length;
	return result;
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
	config.host = slice("127.0.0.1", 9);
	config.username = slice("clipboard-user", 14);
	config.password = slice("clipboard-password", 18);
	return config;
}

static remote_rdp_clipboard_callbacks_v1 valid_callbacks(void)
{
	remote_rdp_clipboard_callbacks_v1 callbacks;

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.state = on_state;
	callbacks.publication = on_publication;
	callbacks.text = on_text;
	callbacks.files = on_files;
	callbacks.local_file_request = on_local_file_request;
	callbacks.remote_file_contents = on_remote_file;
	return callbacks;
}

static remote_rdp_clipboard_publish_file_v1 publish_file(const char* name, uint64_t size,
                                                         uint32_t flags)
{
	remote_rdp_clipboard_publish_file_v1 file;

	memset(&file, 0, sizeof(file));
	file.size = (uint32_t)sizeof(file);
	file.flags = flags;
	file.file_size = size;
	file.name = (const uint8_t*)name;
	file.name_length = strlen(name);
	return file;
}

static int expect_publish_files_invalid(remote_rdp_session* session,
                                        const remote_rdp_clipboard_publish_file_v1* files,
                                        uint32_t count, const char* message)
{
	uint64_t revision = 1;

	CHECK(remote_rdp_session_clipboard_publish_files(session, files, count, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      message);
	CHECK(revision == 0, "invalid publication must leave revision unchanged");
	return 0;
}

static int test_publication_boundaries(remote_rdp_session* session)
{
	remote_rdp_clipboard_publish_file_v1 files[2];
	remote_rdp_clipboard_publish_file_v1 valid;
	remote_rdp_clipboard_publish_file_v1 directory;
	remote_rdp_clipboard_publish_file_v1 duplicate[2];
	remote_rdp_utf8_slice_v1 text;
	uint64_t revision = 1;
	char long_name[300];

	CHECK(remote_rdp_session_clipboard_publish_text(NULL, &text, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_text must reject a null session");
	memset(&text, 0, sizeof(text));
	CHECK(remote_rdp_session_clipboard_publish_text(session, &text, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_text must reject an empty slice");
	text = slice("safe", 4);
	CHECK(remote_rdp_session_clipboard_publish_text(session, &text, &revision) ==
	          REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE,
	      "publish_text must reject use before the clipboard channel is ready");
	CHECK(revision == 0, "unavailable text publication must leave revision unchanged");
	text = slice("bad\0text", 8);
	CHECK(remote_rdp_session_clipboard_publish_text(session, &text, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_text must reject embedded NUL");
	text.data = (const uint8_t*)"\xC0\x80";
	text.length = 2;
	CHECK(remote_rdp_session_clipboard_publish_text(session, &text, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_text must reject invalid UTF-8");

	valid = publish_file("folder\\file.txt", 4, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(remote_rdp_session_clipboard_publish_files(session, &valid, 1, &revision) ==
	          REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE,
	      "publish_files must reject use before the clipboard channel is ready");
	CHECK(revision == 0, "unavailable file publication must leave revision unchanged");

	CHECK(remote_rdp_session_clipboard_publish_files(session, NULL, 1, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_files must reject a null array");
	CHECK(remote_rdp_session_clipboard_publish_files(session, &valid, 0, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_files must reject an empty array");
	CHECK(remote_rdp_session_clipboard_publish_files(
	          session, &valid, REMOTE_RDP_CLIPBOARD_MAX_FILE_COUNT + 1u, &revision) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "publish_files must reject an oversized array");

	files[0] = publish_file("\\absolute.txt", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "absolute path must be rejected") == 0,
	      "absolute path assertion failed");
	files[0] = publish_file("..\\escape.txt", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "parent traversal must be rejected") == 0,
	      "traversal assertion failed");
	files[0] = publish_file("folder\\..\\escape.txt", 1,
	                        REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "middle traversal must be rejected") == 0,
	      "middle traversal assertion failed");
	files[0] = publish_file("CON", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "reserved device name must be rejected") == 0,
	      "device name assertion failed");
	files[0] = publish_file("LPT1", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "LPT1 must be rejected as a reserved device") == 0,
	      "LPT1 assertion failed");
	files[0] = publish_file("lpt9.txt", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "LPT9 with an extension must be rejected") == 0,
	      "LPT9 assertion failed");
	files[0] = publish_file("CLOCK$", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "CLOCK$ must be rejected as a reserved device") == 0,
	      "CLOCK$ assertion failed");
	files[0] = publish_file("trailing.", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "trailing dot must be rejected") == 0,
	      "trailing dot assertion failed");
	files[0] = publish_file("trailing ", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "trailing space must be rejected") == 0,
	      "trailing space assertion failed");
	files[0] = publish_file("name:stream", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "alternate data stream must be rejected") == 0,
	      "ADS assertion failed");
	files[0] = publish_file("bad\0name", 8, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	files[0].name_length = 8;
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "embedded NUL in a file name must be rejected") == 0,
	      "file name NUL assertion failed");
	files[0] = publish_file("too-large.bin", REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES,
	                        REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "files at the 2 GiB limit must be rejected") == 0,
	      "file size assertion failed");
	files[0] = publish_file("unknown.bin", 0, 0);
	CHECK(expect_publish_files_invalid(
	          session, files, 1,
	          "files without a known size must be rejected") == 0,
	      "unknown file size assertion failed");
	directory = publish_file("folder", 1, REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY);
	CHECK(expect_publish_files_invalid(session, &directory, 1,
	                                   "directories with a nonzero size must be rejected") == 0,
	      "directory size assertion failed");
	files[0] = publish_file("bad-flag.txt", 1,
	                        REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN | 0x80000000u);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "unknown file flags must be rejected") == 0,
	      "file flags assertion failed");

	memset(long_name, 'a', sizeof(long_name) - 1u);
	long_name[sizeof(long_name) - 1u] = '\0';
	files[0] = publish_file(long_name, 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(session, files, 1,
	                                   "oversized names must be rejected") == 0,
	      "long name assertion failed");

	duplicate[0] = publish_file("same.txt", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	duplicate[1] = publish_file("SAME.txt", 1, REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(expect_publish_files_invalid(
	          session, duplicate, 2,
	          "case-insensitive duplicate names must be rejected") == 0,
	      "duplicate name assertion failed");
	return 0;
}

static int test_stream_boundaries(remote_rdp_session* session)
{
	remote_rdp_clipboard_file_contents_request_v1 request;
	remote_rdp_clipboard_local_file_response_v1 response;
	remote_rdp_clipboard_cancel_v1 cancel;
	uint64_t generation = 1;

	CHECK(remote_rdp_session_clipboard_get_generation(NULL, &generation) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "get_generation must reject a null session");
	CHECK(remote_rdp_session_clipboard_get_generation(session, NULL) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "get_generation must reject a null output");
	CHECK(remote_rdp_session_clipboard_get_generation(session, &generation) ==
	          REMOTE_RDP_STATUS_OK &&
	          generation == 0,
	      "a fresh clipboard must have generation zero");

	memset(&request, 0, sizeof(request));
	request.size = (uint32_t)sizeof(request);
	request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	request.stream_id = 1;
	request.length = 4;
	CHECK(remote_rdp_session_clipboard_request_remote_file(session, &request) ==
	          REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE,
	      "file contents requests must fail before the clipboard is ready");
	request.flags = 0;
	CHECK(remote_rdp_session_clipboard_request_remote_file(session, &request) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "file contents requests must reject unknown flags");
	request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE;
	request.stream_id = 0;
	CHECK(remote_rdp_session_clipboard_request_remote_file(session, &request) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "file contents requests must reject stream zero");

	memset(&response, 0, sizeof(response));
	response.size = (uint32_t)sizeof(response);
	response.status = REMOTE_RDP_STATUS_OK;
	response.stream_id = 1;
	response.file_size = 1;
	CHECK(remote_rdp_session_clipboard_respond_local_file(session, &response) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "local file responses must fail for an unknown stream");

	memset(&cancel, 0, sizeof(cancel));
	cancel.size = (uint32_t)sizeof(cancel);
	CHECK(remote_rdp_session_clipboard_cancel_file_contents(session, &cancel) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "cancellations without the cancel-all flag must identify a stream");
	cancel.flags = REMOTE_RDP_CLIPBOARD_CANCEL_ALL | 0x80000000u;
	CHECK(remote_rdp_session_clipboard_cancel_file_contents(session, &cancel) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "cancellations must reject unknown flags");
	return 0;
}

int main(void)
{
	remote_rdp_session_config_v1 config = valid_config();
	remote_rdp_callbacks_v1 callbacks;
	remote_rdp_clipboard_callbacks_v1 clipboard_callbacks = valid_callbacks();
	remote_rdp_session* session = NULL;

	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	CHECK(remote_rdp_session_create(&config, &callbacks, &session) == REMOTE_RDP_STATUS_OK,
	      "session creation failed");
	CHECK(remote_rdp_session_register_clipboard_callbacks(session, NULL) ==
	          REMOTE_RDP_STATUS_INVALID_ARGUMENT,
	      "clipboard callbacks must reject a null value");
	CHECK(remote_rdp_session_register_clipboard_callbacks(session, &clipboard_callbacks) ==
	          REMOTE_RDP_STATUS_OK,
	      "clipboard callback registration failed");
	CHECK(remote_rdp_session_register_clipboard_callbacks(session, &clipboard_callbacks) ==
	          REMOTE_RDP_STATUS_INVALID_STATE,
	      "clipboard callbacks must only be registered once");
	CHECK(test_publication_boundaries(session) == 0, "publication boundaries failed");
	CHECK(test_stream_boundaries(session) == 0, "stream boundaries failed");
	CHECK(remote_rdp_session_free(session) == REMOTE_RDP_STATUS_OK, "session free failed");

	printf("result=pass\n");
	return 0;
}
