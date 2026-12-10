#include "../src/clipboard.c"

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

_Static_assert(sizeof(remote_rdp_clipboard_callbacks_v1) == 64,
               "clipboard callbacks ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_file_v1) == 40,
               "clipboard file ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_publish_file_v1) == 32,
               "clipboard publish file ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_file_contents_request_v1) == 40,
               "clipboard file request ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_local_file_response_v1) == 48,
               "clipboard local response ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_remote_file_chunk_v1) == 56,
               "clipboard remote chunk ABI size changed");
_Static_assert(sizeof(remote_rdp_clipboard_cancel_v1) == 24,
               "clipboard cancel ABI size changed");

typedef struct captured_file
{
	uint32_t flags;
	uint32_t list_index;
	uint64_t file_size;
	size_t name_length;
	uint8_t name[512];
} captured_file;

typedef struct clipboard_capture
{
	size_t state_count;
	uint32_t state;
	size_t publication_count;
	uint64_t publication_revision;
	int32_t publication_status;
	size_t text_count;
	uint64_t text_generation;
	size_t text_length;
	int32_t text_status;
	uint8_t text[512];
	bool text_truncated;
	size_t files_count;
	uint64_t files_generation;
	uint32_t file_result_count;
	int32_t files_status;
	captured_file files[4];
	bool files_truncated;
	size_t local_request_count;
	remote_rdp_clipboard_file_contents_request_v1 local_request;
	size_t chunk_count;
	remote_rdp_clipboard_remote_file_chunk_v1 chunk;
	uint8_t chunk_data[512];
	bool chunk_truncated;
} clipboard_capture;

typedef struct client_capture
{
	UINT format_list_result;
	UINT file_contents_request_result;
	size_t format_list_calls;
	uint32_t format_count;
	uint32_t format_ids[4];
	char format_names[4][64];
	bool formats_truncated;
	size_t format_list_response_count;
	UINT16 format_list_response_flags;
	size_t format_data_request_count;
	uint32_t format_data_request_ids[8];
	size_t format_data_response_count;
	UINT16 format_data_response_flags;
	uint32_t format_data_response_length;
	uint8_t format_data_response[8192];
	bool format_data_response_truncated;
	size_t file_request_count;
	CLIPRDR_FILE_CONTENTS_REQUEST file_requests[8];
	size_t file_response_count;
	UINT16 file_response_flags;
	uint32_t file_response_stream_id;
	uint32_t file_response_length;
	uint8_t file_response_data[256];
	bool file_response_truncated;
} client_capture;

static client_capture g_client;
static CLIPRDR_FILE_CONTENTS_RESPONSE last_file_response;
static size_t file_response_count;
static remote_rdp_clipboard_remote_file_chunk_v1 last_chunk;
static size_t chunk_count;

static void reset_client_capture(void)
{
	memset(&g_client, 0, sizeof(g_client));
}

static void copy_name(char* destination, size_t capacity, const char* source,
                      bool* truncated)
{
	size_t length = 0;

	if (destination == NULL || capacity == 0)
		return;
	destination[0] = '\0';
	if (source == NULL)
		return;
	length = strlen(source);
	if (length >= capacity)
	{
		length = capacity - 1;
		if (truncated != NULL)
			*truncated = true;
	}
	memcpy(destination, source, length);
	destination[length] = '\0';
}

static UINT capture_client_capabilities(CliprdrClientContext* context,
                                        const CLIPRDR_CAPABILITIES* capabilities)
{
	(void)context;
	(void)capabilities;
	return CHANNEL_RC_OK;
}

static UINT capture_client_format_list(CliprdrClientContext* context,
                                       const CLIPRDR_FORMAT_LIST* format_list)
{
	(void)context;
	g_client.format_list_calls++;
	g_client.format_count = format_list != NULL ? format_list->numFormats : 0;
	if (format_list != NULL && format_list->formats != NULL)
	{
		for (uint32_t index = 0;
		     index < format_list->numFormats &&
		     index < sizeof(g_client.format_ids) / sizeof(g_client.format_ids[0]);
		     index++)
		{
			g_client.format_ids[index] = format_list->formats[index].formatId;
			copy_name(g_client.format_names[index], sizeof(g_client.format_names[index]),
			          format_list->formats[index].formatName, &g_client.formats_truncated);
		}
	}
	return g_client.format_list_result;
}

static UINT capture_client_format_list_response(
    CliprdrClientContext* context, const CLIPRDR_FORMAT_LIST_RESPONSE* response)
{
	(void)context;
	g_client.format_list_response_count++;
	g_client.format_list_response_flags = response != NULL ? response->common.msgFlags : 0;
	return CHANNEL_RC_OK;
}

static UINT capture_client_format_data_request(
    CliprdrClientContext* context, const CLIPRDR_FORMAT_DATA_REQUEST* request)
{
	(void)context;
	if (request != NULL &&
	    g_client.format_data_request_count <
	        sizeof(g_client.format_data_request_ids) /
	            sizeof(g_client.format_data_request_ids[0]))
		g_client.format_data_request_ids[g_client.format_data_request_count] =
		    request->requestedFormatId;
	g_client.format_data_request_count++;
	return CHANNEL_RC_OK;
}

static UINT capture_client_format_data_response(
    CliprdrClientContext* context, const CLIPRDR_FORMAT_DATA_RESPONSE* response)
{
	uint32_t length = response != NULL ? response->common.dataLen : 0;

	(void)context;
	g_client.format_data_response_count++;
	g_client.format_data_response_flags = response != NULL ? response->common.msgFlags : 0;
	g_client.format_data_response_length = length;
	if (length > sizeof(g_client.format_data_response))
	{
		length = (uint32_t)sizeof(g_client.format_data_response);
		g_client.format_data_response_truncated = true;
	}
	if (length > 0 && response != NULL && response->requestedFormatData != NULL)
		memcpy(g_client.format_data_response, response->requestedFormatData, length);
	return CHANNEL_RC_OK;
}

static UINT capture_client_file_contents_request(
    CliprdrClientContext* context, const CLIPRDR_FILE_CONTENTS_REQUEST* request)
{
	(void)context;
	if (request != NULL &&
	    g_client.file_request_count <
	        sizeof(g_client.file_requests) / sizeof(g_client.file_requests[0]))
		g_client.file_requests[g_client.file_request_count] = *request;
	g_client.file_request_count++;
	return g_client.file_contents_request_result;
}

static UINT capture_client_file_contents_response(
    CliprdrClientContext* context, const CLIPRDR_FILE_CONTENTS_RESPONSE* response)
{
	uint32_t length = response != NULL ? response->cbRequested : 0;

	(void)context;
	g_client.file_response_count++;
	g_client.file_response_flags = response != NULL ? response->common.msgFlags : 0;
	g_client.file_response_stream_id = response != NULL ? response->streamId : 0;
	g_client.file_response_length = length;
	if (length > sizeof(g_client.file_response_data))
	{
		length = (uint32_t)sizeof(g_client.file_response_data);
		g_client.file_response_truncated = true;
	}
	if (length > 0 && response != NULL && response->requestedData != NULL)
		memcpy(g_client.file_response_data, response->requestedData, length);
	return CHANNEL_RC_OK;
}

static void capture_state(void* user, uint32_t state)
{
	clipboard_capture* capture = (clipboard_capture*)user;

	capture->state_count++;
	capture->state = state;
}

static void capture_publication(void* user, uint64_t revision, int32_t status)
{
	clipboard_capture* capture = (clipboard_capture*)user;

	capture->publication_count++;
	capture->publication_revision = revision;
	capture->publication_status = status;
}

static void capture_text(void* user, uint64_t generation, const uint8_t* utf8_text,
                         size_t utf8_length, int32_t status)
{
	clipboard_capture* capture = (clipboard_capture*)user;

	capture->text_count++;
	capture->text_generation = generation;
	capture->text_status = status;
	capture->text_length = utf8_length;
	if (utf8_length > sizeof(capture->text))
	{
		utf8_length = sizeof(capture->text);
		capture->text_truncated = true;
	}
	if (utf8_length > 0 && utf8_text != NULL)
		memcpy(capture->text, utf8_text, utf8_length);
}

static void capture_files(void* user, uint64_t generation,
                          const remote_rdp_clipboard_file_v1* files,
                          uint32_t file_count, int32_t status)
{
	clipboard_capture* capture = (clipboard_capture*)user;

	capture->files_count++;
	capture->files_generation = generation;
	capture->file_result_count = file_count;
	capture->files_status = status;
	if (files == NULL)
		return;
	if (file_count > sizeof(capture->files) / sizeof(capture->files[0]))
	{
		file_count = (uint32_t)(sizeof(capture->files) / sizeof(capture->files[0]));
		capture->files_truncated = true;
	}
	for (uint32_t index = 0; index < file_count; index++)
	{
		size_t name_length = files[index].name_length;

		capture->files[index].flags = files[index].flags;
		capture->files[index].list_index = files[index].list_index;
		capture->files[index].file_size = files[index].file_size;
		capture->files[index].name_length = name_length;
		if (name_length > sizeof(capture->files[index].name))
		{
			name_length = sizeof(capture->files[index].name);
			capture->files_truncated = true;
		}
		if (name_length > 0 && files[index].name != NULL)
			memcpy(capture->files[index].name, files[index].name, name_length);
	}
}

static void capture_local_request(
    void* user, const remote_rdp_clipboard_file_contents_request_v1* request)
{
	clipboard_capture* capture = (clipboard_capture*)user;

	capture->local_request_count++;
	if (request != NULL)
		capture->local_request = *request;
}

static void capture_chunk(void* user,
                          const remote_rdp_clipboard_remote_file_chunk_v1* chunk)
{
	clipboard_capture* capture = (clipboard_capture*)user;
	size_t length = chunk != NULL ? chunk->data_length : 0;

	capture->chunk_count++;
	if (chunk != NULL)
		capture->chunk = *chunk;
	if (length > sizeof(capture->chunk_data))
	{
		length = sizeof(capture->chunk_data);
		capture->chunk_truncated = true;
	}
	if (length > 0 && chunk != NULL && chunk->data != NULL)
		memcpy(capture->chunk_data, chunk->data, length);
}

static void initialize_context(CliprdrClientContext* context)
{
	memset(context, 0, sizeof(*context));
	context->ClientCapabilities = capture_client_capabilities;
	context->ClientFormatList = capture_client_format_list;
	context->ClientFormatListResponse = capture_client_format_list_response;
	context->ClientFormatDataRequest = capture_client_format_data_request;
	context->ClientFormatDataResponse = capture_client_format_data_response;
	context->ClientFileContentsRequest = capture_client_file_contents_request;
	context->ClientFileContentsResponse = capture_client_file_contents_response;
}

static UINT capture_file_response(CliprdrClientContext* context,
                                  const CLIPRDR_FILE_CONTENTS_RESPONSE* response)
{
	(void)context;
	last_file_response = *response;
	file_response_count++;
	return CHANNEL_RC_OK;
}

static void capture_remote_chunk(void* user,
                                 const remote_rdp_clipboard_remote_file_chunk_v1* chunk)
{
	(void)user;
	last_chunk = *chunk;
	chunk_count++;
}

static bridge_clipboard* create_ready_clipboard(
    clipboard_capture* capture, CliprdrClientContext* context)
{
	remote_rdp_clipboard_callbacks_v1 callbacks;
	bridge_clipboard* clipboard = bridge_clipboard_new();

	if (clipboard == NULL)
		return NULL;
	initialize_context(context);
	memset(capture, 0, sizeof(*capture));
	reset_client_capture();
	memset(&callbacks, 0, sizeof(callbacks));
	callbacks.size = (uint32_t)sizeof(callbacks);
	callbacks.user = capture;
	callbacks.state = capture_state;
	callbacks.publication = capture_publication;
	callbacks.text = capture_text;
	callbacks.files = capture_files;
	callbacks.local_file_request = capture_local_request;
	callbacks.remote_file_contents = capture_chunk;
	if (bridge_clipboard_register_callbacks(clipboard, &callbacks) != REMOTE_RDP_STATUS_OK)
	{
		bridge_clipboard_free(clipboard);
		return NULL;
	}
	bridge_clipboard_session_started(clipboard);
	bridge_clipboard_channel_connected(clipboard, context);
	if (on_monitor_ready(context, NULL) != CHANNEL_RC_OK)
	{
		bridge_clipboard_free(clipboard);
		return NULL;
	}
	reset_client_capture();
	memset(capture, 0, sizeof(*capture));
	return clipboard;
}

static bool make_channel_ready(bridge_clipboard* clipboard,
                               clipboard_capture* capture,
                               CliprdrClientContext* context)
{
	initialize_context(context);
	reset_client_capture();
	memset(capture, 0, sizeof(*capture));
	bridge_clipboard_channel_connected(clipboard, context);
	if (on_monitor_ready(context, NULL) != CHANNEL_RC_OK)
		return false;
	reset_client_capture();
	memset(capture, 0, sizeof(*capture));
	return true;
}

static UINT send_format_list_response(CliprdrClientContext* context, UINT16 flags)
{
	CLIPRDR_FORMAT_LIST_RESPONSE response;

	memset(&response, 0, sizeof(response));
	response.common.msgType = CB_FORMAT_LIST_RESPONSE;
	response.common.msgFlags = flags;
	return on_server_format_list_response(context, &response);
}

static remote_rdp_clipboard_publish_file_v1 published_file(const char* name,
                                                          uint64_t size,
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

static size_t active_local_stream_count(const bridge_clipboard* clipboard)
{
	size_t count = 0;

	for (size_t index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (clipboard->local_streams[index].active)
			count++;
	}
	return count;
}

static size_t active_remote_stream_count(const bridge_clipboard* clipboard)
{
	size_t count = 0;

	for (size_t index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (clipboard->remote_streams[index].active)
			count++;
	}
	return count;
}

static int test_local_zero_length_range(void)
{
	bridge_clipboard* clipboard = bridge_clipboard_new();
	CliprdrClientContext context;
	CLIPRDR_FILE_CONTENTS_REQUEST request;

	CHECK(clipboard != NULL, "clipboard allocation failed");
	memset(&context, 0, sizeof(context));
	memset(&request, 0, sizeof(request));
	last_file_response = (CLIPRDR_FILE_CONTENTS_RESPONSE){ 0 };
	file_response_count = 0;
	context.custom = clipboard;
	context.ClientFileContentsResponse = capture_file_response;
	clipboard->channel = &context;
	clipboard->local_content.files =
	    (clipboard_local_file*)calloc(1, sizeof(clipboard->local_content.files[0]));
	CHECK(clipboard->local_content.files != NULL, "local file allocation failed");
	clipboard->local_content.valid = true;
	clipboard->local_content.file_count = 1;
	clipboard->local_content.files[0].size = 4;

	request.streamId = 7;
	request.listIndex = 0;
	request.dwFlags = FILECONTENTS_RANGE;
	request.cbRequested = 0;
	CHECK(on_server_file_contents_request(&context, &request) == CHANNEL_RC_OK,
	      "zero-length range request did not complete explicitly");
	CHECK(file_response_count == 1, "zero-length range request must fail once");
	CHECK(last_file_response.streamId == 7 &&
	          last_file_response.common.msgFlags == CB_RESPONSE_FAIL,
	      "zero-length range request did not return a failure response");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_remote_size_updates_entry(void)
{
	bridge_clipboard* clipboard = bridge_clipboard_new();
	CliprdrClientContext context;
	CLIPRDR_FILE_CONTENTS_RESPONSE response;
	uint64_t file_size = 1234;

	CHECK(clipboard != NULL, "clipboard allocation failed");
	memset(&context, 0, sizeof(context));
	memset(&response, 0, sizeof(response));
	last_chunk = (remote_rdp_clipboard_remote_file_chunk_v1){ 0 };
	chunk_count = 0;
	context.custom = clipboard;
	clipboard->channel = &context;
	clipboard->callbacks.remote_file_contents = capture_remote_chunk;
	clipboard->remote_generation = 9;
	clipboard->remote_files.entries =
	    (remote_rdp_clipboard_file_v1*)calloc(1, sizeof(clipboard->remote_files.entries[0]));
	clipboard->remote_files.names =
	    (uint8_t**)calloc(1, sizeof(clipboard->remote_files.names[0]));
	CHECK(clipboard->remote_files.entries != NULL && clipboard->remote_files.names != NULL,
	      "remote file allocation failed");
	clipboard->remote_files.count = 1;
	clipboard->remote_streams[0].active = true;
	clipboard->remote_streams[0].sent = true;
	clipboard->remote_streams[0].generation = 9;
	clipboard->remote_streams[0].stream_id = 11;
	clipboard->remote_streams[0].list_index = 0;
	clipboard->remote_streams[0].flags = FILECONTENTS_SIZE;

	response.common.msgType = CB_FILECONTENTS_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_OK;
	response.streamId = 11;
	response.cbRequested = (UINT32)sizeof(file_size);
	response.requestedData = (const BYTE*)&file_size;
	CHECK(on_server_file_contents_response(&context, &response) == CHANNEL_RC_OK,
	      "size response handling failed");
	CHECK(clipboard->remote_files.entries[0].file_size == file_size,
	      "size response did not update the remote file size");
	CHECK((clipboard->remote_files.entries[0].flags &
	       REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN) != 0,
	      "size response did not mark the remote file size as known");
	CHECK(chunk_count == 1 && last_chunk.status == REMOTE_RDP_STATUS_OK &&
	          last_chunk.file_size == file_size,
	      "size response did not emit the updated chunk");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_local_text_round_trip(void)
{
	static const char text[] = "A\xE4\xB8\x96\xE7\x95\x8C";
	static const WCHAR expected[] = { L'A', (WCHAR)0x4E16, (WCHAR)0x754C, L'\0' };
	clipboard_capture capture;
	CliprdrClientContext context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &context);
	remote_rdp_utf8_slice_v1 slice;
	CLIPRDR_FORMAT_DATA_REQUEST request;
	uint64_t revision = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	slice.data = (const uint8_t*)text;
	slice.length = sizeof(text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "text publication was rejected");
	CHECK(revision == 1, "text publication revision mismatch");
	CHECK(clipboard->publication.busy && !clipboard->publication.awaiting_response,
	      "text publication must wait for the event-loop send");
	CHECK(bridge_clipboard_process(clipboard), "text publication was not sent");
	CHECK(g_client.format_list_calls == 1 && g_client.format_count == 1 &&
	          g_client.format_ids[0] == CF_UNICODETEXT,
	      "text publication did not send a text-only format list");
	CHECK(send_format_list_response(&context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "text publication acknowledgement failed");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_revision == revision &&
	          capture.publication_status == REMOTE_RDP_STATUS_OK,
	      "text publication acknowledgement was not surfaced");
	CHECK(clipboard->local_content.valid &&
	          clipboard->local_content.revision == revision &&
	          clipboard->local_content.text_length == sizeof(expected),
	      "acknowledged text content was not committed");

	memset(&request, 0, sizeof(request));
	request.common.msgType = CB_FORMAT_DATA_REQUEST;
	request.requestedFormatId = CF_UNICODETEXT;
	CHECK(on_server_format_data_request(&context, &request) == CHANNEL_RC_OK,
	      "local text data request failed");
	CHECK(g_client.format_data_response_count == 1 &&
	          g_client.format_data_response_flags == CB_RESPONSE_OK,
	      "local text data response was not successful");
	CHECK(g_client.format_data_response_length == sizeof(expected) &&
	          memcmp(g_client.format_data_response, expected, sizeof(expected)) == 0,
	      "local text data response did not contain UTF-16 with the terminator");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_local_files_round_trip(void)
{
	static const char folder_name[] = "folder";
	static const char file_name[] = "folder\\note.txt";
	static const uint8_t file_data[] = "abcd";
	remote_rdp_clipboard_publish_file_v1 files[2];
	remote_rdp_clipboard_local_file_response_v1 local_response;
	clipboard_capture capture;
	CliprdrClientContext context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &context);
	CLIPRDR_FORMAT_DATA_REQUEST format_request;
	CLIPRDR_FILE_CONTENTS_REQUEST file_request;
	FILEDESCRIPTORW* descriptors = NULL;
	UINT32 descriptor_count = 0;
	uint64_t revision = 0;
	uint64_t reported_size = 0;
	size_t prior_responses = 0;
	size_t prior_callbacks = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	files[0] = published_file(folder_name, 0, REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY);
	files[1] = published_file(file_name, sizeof(file_data) - 1u,
	                          REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(bridge_clipboard_publish_files(clipboard, files, 2, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "file publication was rejected");
	CHECK(bridge_clipboard_process(clipboard), "file publication was not sent");
	CHECK(g_client.format_list_calls == 1 && g_client.format_count == 2 &&
	          g_client.format_ids[0] == clipboard->file_group_descriptor_format_id &&
	          g_client.format_ids[1] == clipboard->file_contents_format_id &&
	          strcmp(g_client.format_names[0], "FileGroupDescriptorW") == 0 &&
	          strcmp(g_client.format_names[1], "FileContents") == 0,
	      "file publication format list mismatch");
	CHECK(send_format_list_response(&context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "file publication acknowledgement failed");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_status == REMOTE_RDP_STATUS_OK &&
	          capture.publication_revision == revision,
	      "file publication acknowledgement was not surfaced");

	memset(&format_request, 0, sizeof(format_request));
	format_request.common.msgType = CB_FORMAT_DATA_REQUEST;
	format_request.requestedFormatId = clipboard->file_group_descriptor_format_id;
	CHECK(on_server_format_data_request(&context, &format_request) == CHANNEL_RC_OK,
	      "file descriptor request failed");
	CHECK(g_client.format_data_response_flags == CB_RESPONSE_OK,
	      "file descriptor response failed");
	CHECK(cliprdr_parse_file_list(g_client.format_data_response,
	                              g_client.format_data_response_length, &descriptors,
	                              &descriptor_count) == ERROR_SUCCESS,
	      "file descriptor response could not be parsed");
	CHECK(descriptor_count == 2, "file descriptor count mismatch");
	CHECK((descriptors[0].dwFlags & FD_ATTRIBUTES) != 0 &&
	          (descriptors[0].dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 &&
	          wcscmp(descriptors[0].cFileName, L"folder") == 0,
	      "directory descriptor mismatch");
	CHECK(descriptors[1].nFileSizeHigh == 0 &&
	          descriptors[1].nFileSizeLow == sizeof(file_data) - 1u &&
	          wcscmp(descriptors[1].cFileName, L"folder\\note.txt") == 0,
	      "file descriptor mismatch");
	free(descriptors);
	descriptors = NULL;

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 41;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_SIZE;
	file_request.cbRequested = (UINT32)sizeof(uint64_t);
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "local file size request failed");
	CHECK(g_client.file_response_count == 1 &&
	          g_client.file_response_flags == CB_RESPONSE_OK &&
	          g_client.file_response_stream_id == 41 &&
	          g_client.file_response_length == sizeof(reported_size),
	      "local file size was not answered from native metadata");
	CHECK(capture.local_request_count == 0,
	      "local file size request reached the managed callback");
	memcpy(&reported_size, g_client.file_response_data, sizeof(reported_size));
	CHECK(reported_size == sizeof(file_data) - 1u,
	      "local file size response value mismatch");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 42;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.nPositionLow = 1;
	file_request.cbRequested = 2;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "local file range request failed");
	CHECK(capture.local_request_count == 1 &&
	          capture.local_request.generation == revision &&
	          capture.local_request.stream_id == 42 &&
	          capture.local_request.flags == REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE &&
	          capture.local_request.offset == 1 && capture.local_request.length == 2,
	      "local file range request callback mismatch");
	memset(&local_response, 0, sizeof(local_response));
	local_response.size = (uint32_t)sizeof(local_response);
	local_response.status = REMOTE_RDP_STATUS_OK;
	local_response.generation = revision;
	local_response.stream_id = 42;
	local_response.file_size = sizeof(file_data) - 1u;
	local_response.data = file_data + 1;
	local_response.data_length = 2;
	CHECK(bridge_clipboard_respond_local_file(clipboard, &local_response) ==
	          REMOTE_RDP_STATUS_OK,
	      "local file range response was rejected");
	CHECK(bridge_clipboard_process(clipboard), "local file range response was not sent");
	CHECK(g_client.file_response_count == 2 &&
	          g_client.file_response_flags == CB_RESPONSE_OK &&
	          g_client.file_response_stream_id == 42 &&
	          g_client.file_response_length == 2 &&
	          memcmp(g_client.file_response_data, "bc", 2) == 0,
	      "local file range response mismatch");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 46;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.cbRequested = REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES + 1u;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "oversized local file range request handling failed");
	CHECK(capture.local_request_count == 1 &&
	          active_local_stream_count(clipboard) == 0 &&
	          g_client.file_response_count == 3 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 46,
	      "oversized local file range request was not rejected before the managed callback");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 45;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.nPositionLow = sizeof(file_data) - 2u;
	file_request.cbRequested = (UINT32)sizeof(uint64_t);
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "local file short tail request failed");
	CHECK(capture.local_request_count == 2 &&
	          capture.local_request.stream_id == 45 &&
	          capture.local_request.offset == sizeof(file_data) - 2u &&
	          capture.local_request.length == 1,
	      "local file short tail request was not clamped to the remaining range");
	memset(&local_response, 0, sizeof(local_response));
	local_response.size = (uint32_t)sizeof(local_response);
	local_response.status = REMOTE_RDP_STATUS_OK;
	local_response.generation = revision;
	local_response.stream_id = 45;
	local_response.file_size = sizeof(file_data) - 1u;
	local_response.data = file_data + sizeof(file_data) - 2u;
	local_response.data_length = 1;
	CHECK(bridge_clipboard_respond_local_file(clipboard, &local_response) ==
	          REMOTE_RDP_STATUS_OK,
	      "local file short tail response was rejected");
	CHECK(bridge_clipboard_process(clipboard),
	      "local file short tail response was not sent");
	CHECK(g_client.file_response_count == 4 &&
	          g_client.file_response_flags == CB_RESPONSE_OK &&
	          g_client.file_response_stream_id == 45 &&
	          g_client.file_response_length == 1 &&
	          memcmp(g_client.file_response_data, "d", 1) == 0,
	      "local file short tail response mismatch");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 0;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.nPositionLow = 2;
	file_request.cbRequested = 1;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "zero streamId local file range request failed");
	CHECK(capture.local_request_count == 3 &&
	          capture.local_request.stream_id == 0 &&
	          capture.local_request.offset == 2 &&
	          capture.local_request.length == 1,
	      "zero streamId local file range request did not reach the managed callback unchanged");
	memset(&local_response, 0, sizeof(local_response));
	local_response.size = (uint32_t)sizeof(local_response);
	local_response.status = REMOTE_RDP_STATUS_OK;
	local_response.generation = revision;
	local_response.stream_id = 0;
	local_response.file_size = sizeof(file_data) - 1u;
	local_response.data = file_data + 2;
	local_response.data_length = 1;
	CHECK(bridge_clipboard_respond_local_file(clipboard, &local_response) ==
	          REMOTE_RDP_STATUS_OK,
	      "zero streamId local file range response was rejected");
	CHECK(bridge_clipboard_process(clipboard),
	      "zero streamId local file range response was not sent");
	CHECK(g_client.file_response_count == 5 &&
	          g_client.file_response_flags == CB_RESPONSE_OK &&
	          g_client.file_response_stream_id == 0 &&
	          g_client.file_response_length == 1 &&
	          memcmp(g_client.file_response_data, "c", 1) == 0,
	      "zero streamId local file range response did not preserve the streamId");

	prior_responses = g_client.file_response_count;
	prior_callbacks = capture.local_request_count;
	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 47;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.cbRequested = 0;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "zero-length local file range request handling failed");
	CHECK(g_client.file_response_count == prior_responses + 1 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 47 &&
	          capture.local_request_count == prior_callbacks &&
	          active_local_stream_count(clipboard) == 0,
	      "zero-length local file range request was not rejected before the managed callback");

	prior_responses = g_client.file_response_count;
	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 48;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.nPositionLow = sizeof(file_data) - 1u;
	file_request.cbRequested = 1;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "end-of-file local file range request handling failed");
	CHECK(g_client.file_response_count == prior_responses + 1 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 48 &&
	          capture.local_request_count == prior_callbacks &&
	          active_local_stream_count(clipboard) == 0,
	      "end-of-file local file range request was not rejected before the managed callback");

	prior_responses = g_client.file_response_count;
	prior_callbacks = capture.local_request_count;
	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 43;
	file_request.listIndex = 0;
	file_request.dwFlags = FILECONTENTS_SIZE;
	file_request.cbRequested = (UINT32)sizeof(uint64_t);
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "directory size request did not complete explicitly");
	CHECK(g_client.file_response_count == prior_responses + 1 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL,
	      "directory contents request did not fail");
	CHECK(capture.local_request_count == prior_callbacks,
	      "directory contents request reached the local file callback");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 44;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.cbRequested = sizeof(file_data) - 1u;
	CHECK(on_server_file_contents_request(&context, &file_request) == CHANNEL_RC_OK,
	      "local file failure request failed");
	memset(&local_response, 0, sizeof(local_response));
	local_response.size = (uint32_t)sizeof(local_response);
	local_response.status = REMOTE_RDP_STATUS_CANCELLED;
	local_response.generation = revision;
	local_response.stream_id = 44;
	local_response.file_size = sizeof(file_data) - 1u;
	CHECK(bridge_clipboard_respond_local_file(clipboard, &local_response) ==
	          REMOTE_RDP_STATUS_OK,
	      "local file failure response was rejected");
	CHECK(bridge_clipboard_process(clipboard), "local file failure response was not sent");
	CHECK(g_client.file_response_count == prior_responses + 2 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 44,
	      "local file failure response mismatch");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_remote_format_list_and_file_round_trip(void)
{
	static const WCHAR remote_text[] = { L'R', L'e', L'm', L'o', L't', L'e', L'\0' };
	static const WCHAR replacement_text[] = { L'N', L'e', L'w', L'\0' };
	char file_group_name[] = "FileGroupDescriptorW";
	char file_contents_name[] = "FileContents";
	CLIPRDR_FORMAT formats[3];
	CLIPRDR_FORMAT replacement_formats[1];
	CLIPRDR_FORMAT_LIST format_list;
	CLIPRDR_FORMAT_LIST replacement_list;
	CLIPRDR_FORMAT_DATA_RESPONSE format_response;
	remote_rdp_clipboard_file_contents_request_v1 file_request;
	CLIPRDR_FILE_CONTENTS_RESPONSE file_response;
	clipboard_capture capture;
	CliprdrClientContext context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &context);
	FILEDESCRIPTORW descriptors[2];
	BYTE* serialized = NULL;
	UINT32 serialized_length = 0;
	uint64_t generation = 0;
	uint64_t remote_size = 5;
	size_t prior_chunks = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	memset(formats, 0, sizeof(formats));
	formats[0].formatId = CF_UNICODETEXT;
	formats[1].formatId = 0xC101;
	formats[1].formatName = file_group_name;
	formats[2].formatId = 0xC102;
	formats[2].formatName = file_contents_name;
	memset(&format_list, 0, sizeof(format_list));
	format_list.common.msgType = CB_FORMAT_LIST;
	format_list.numFormats = 3;
	format_list.formats = formats;
	CHECK(on_server_format_list(&context, &format_list) == CHANNEL_RC_OK,
	      "remote format list handling failed");
	CHECK(bridge_clipboard_get_generation(clipboard, &generation) ==
	          REMOTE_RDP_STATUS_OK &&
	          generation == 1,
	      "remote format list did not advance generation");
	CHECK(g_client.format_list_response_count == 1 &&
	          g_client.format_list_response_flags == CB_RESPONSE_OK,
	      "remote format list was not acknowledged");
	CHECK(g_client.format_data_request_count == 2 &&
	          g_client.format_data_request_ids[0] == CF_UNICODETEXT &&
	          g_client.format_data_request_ids[1] == 0xC101,
	      "remote format list did not request text and descriptors");

	memset(&format_response, 0, sizeof(format_response));
	format_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	format_response.common.msgFlags = CB_RESPONSE_OK;
	format_response.common.dataLen = (UINT32)sizeof(remote_text);
	format_response.requestedFormatData = (const BYTE*)remote_text;
	CHECK(on_server_format_data_response(&context, &format_response) == CHANNEL_RC_OK,
	      "remote text response handling failed");
	CHECK(capture.text_count == 1 && capture.text_generation == generation &&
	          capture.text_status == REMOTE_RDP_STATUS_OK &&
	          capture.text_length == 6 &&
	          memcmp(capture.text, "Remote", 6) == 0,
	      "remote text callback mismatch");

	memset(descriptors, 0, sizeof(descriptors));
	descriptors[0].dwFlags = (DWORD)(FD_ATTRIBUTES | FD_UNICODE);
	descriptors[0].dwFileAttributes = FILE_ATTRIBUTE_DIRECTORY;
	wmemcpy(descriptors[0].cFileName, L"shared",
	        wcslen(L"shared") + 1u);
	descriptors[1].dwFlags = (DWORD)(FD_ATTRIBUTES | FD_UNICODE);
	descriptors[1].dwFileAttributes = FILE_ATTRIBUTE_NORMAL;
	wmemcpy(descriptors[1].cFileName, L"shared\\data.bin",
	        wcslen(L"shared\\data.bin") + 1u);
	CHECK(cliprdr_serialize_file_list_ex(CB_STREAM_FILECLIP_ENABLED, descriptors, 2,
	                                     &serialized, &serialized_length) == ERROR_SUCCESS,
	      "remote descriptor serialization failed");
	memset(&format_response, 0, sizeof(format_response));
	format_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	format_response.common.msgFlags = CB_RESPONSE_OK;
	format_response.common.dataLen = serialized_length;
	format_response.requestedFormatData = serialized;
	CHECK(on_server_format_data_response(&context, &format_response) == CHANNEL_RC_OK,
	      "remote file descriptor response handling failed");
	free(serialized);
	serialized = NULL;
	CHECK(capture.files_count == 1 && capture.files_generation == generation &&
	          capture.files_status == REMOTE_RDP_STATUS_OK &&
	          capture.file_result_count == 2,
	      "remote file callback mismatch");
	CHECK(capture.files[0].name_length == strlen("shared") &&
	          memcmp(capture.files[0].name, "shared", strlen("shared")) == 0 &&
	          (capture.files[0].flags & REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY) != 0,
	      "remote directory callback mismatch");
	CHECK(capture.files[1].name_length == strlen("shared\\data.bin") &&
	          memcmp(capture.files[1].name, "shared\\data.bin",
	                 strlen("shared\\data.bin")) == 0 &&
	          (capture.files[1].flags & REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY) == 0,
	      "remote file callback name mismatch");

	memset(&file_request, 0, sizeof(file_request));
	file_request.size = (uint32_t)sizeof(file_request);
	file_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE;
	file_request.stream_id = 51;
	file_request.list_index = 1;
	file_request.generation = generation;
	file_request.length = (uint32_t)sizeof(uint64_t);
	CHECK(bridge_clipboard_request_remote_file(clipboard, &file_request) ==
	          REMOTE_RDP_STATUS_OK,
	      "remote file size request was rejected");
	CHECK(bridge_clipboard_process(clipboard), "remote file size request was not sent");
	CHECK(g_client.file_request_count == 1 &&
	          g_client.file_requests[0].streamId == 51 &&
	          g_client.file_requests[0].listIndex == 1 &&
	          g_client.file_requests[0].dwFlags == FILECONTENTS_SIZE &&
	          g_client.file_requests[0].cbRequested == sizeof(uint64_t),
	      "remote file size request mismatch");
	memset(&file_response, 0, sizeof(file_response));
	file_response.common.msgType = CB_FILECONTENTS_RESPONSE;
	file_response.common.msgFlags = CB_RESPONSE_OK;
	file_response.streamId = 51;
	file_response.cbRequested = (UINT32)sizeof(remote_size);
	file_response.requestedData = (const BYTE*)&remote_size;
	CHECK(on_server_file_contents_response(&context, &file_response) == CHANNEL_RC_OK,
	      "remote file size response handling failed");
	CHECK(capture.chunk_count == 1 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_OK &&
	          capture.chunk.generation == generation &&
	          capture.chunk.stream_id == 51 && capture.chunk.file_size == remote_size &&
	          capture.chunk.data_length == sizeof(remote_size) &&
	          memcmp(capture.chunk_data, &remote_size, sizeof(remote_size)) == 0,
	      "remote file size callback mismatch");
	CHECK(clipboard->remote_files.entries[1].file_size == remote_size &&
	          (clipboard->remote_files.entries[1].flags &
	           REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN) != 0,
	      "remote file size was not committed");

	memset(&file_request, 0, sizeof(file_request));
	file_request.size = (uint32_t)sizeof(file_request);
	file_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	file_request.stream_id = 52;
	file_request.list_index = 1;
	file_request.generation = generation;
	file_request.offset = 1;
	file_request.length = 3;
	CHECK(bridge_clipboard_request_remote_file(clipboard, &file_request) ==
	          REMOTE_RDP_STATUS_OK,
	      "remote file range request was rejected");
	CHECK(bridge_clipboard_process(clipboard), "remote file range request was not sent");
	CHECK(g_client.file_request_count == 2 &&
	          g_client.file_requests[1].streamId == 52 &&
	          g_client.file_requests[1].dwFlags == FILECONTENTS_RANGE &&
	          g_client.file_requests[1].nPositionLow == 1 &&
	          g_client.file_requests[1].cbRequested == 3,
	      "remote file range request mismatch");
	memset(&file_response, 0, sizeof(file_response));
	file_response.common.msgType = CB_FILECONTENTS_RESPONSE;
	file_response.common.msgFlags = CB_RESPONSE_OK;
	file_response.streamId = 52;
	file_response.cbRequested = 3;
	file_response.requestedData = (const BYTE*)"bcd";
	CHECK(on_server_file_contents_response(&context, &file_response) == CHANNEL_RC_OK,
	      "remote file range response handling failed");
	CHECK(capture.chunk_count == 2 && capture.chunk.status == REMOTE_RDP_STATUS_OK &&
	          capture.chunk.offset == 1 && capture.chunk.data_length == 3 &&
	          memcmp(capture.chunk_data, "bcd", 3) == 0,
	      "remote file range callback mismatch");

	memset(&file_request, 0, sizeof(file_request));
	file_request.size = (uint32_t)sizeof(file_request);
	file_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	file_request.stream_id = 53;
	file_request.list_index = 1;
	file_request.generation = generation;
	file_request.offset = 2;
	file_request.length = 2;
	CHECK(bridge_clipboard_request_remote_file(clipboard, &file_request) ==
	          REMOTE_RDP_STATUS_OK,
	      "malformed remote range request was rejected early");
	CHECK(bridge_clipboard_process(clipboard),
	      "malformed remote range request was not sent");
	memset(&file_response, 0, sizeof(file_response));
	file_response.common.msgType = CB_FILECONTENTS_RESPONSE;
	file_response.common.msgFlags = CB_RESPONSE_OK;
	file_response.streamId = 53;
	file_response.cbRequested = 3;
	file_response.requestedData = (const BYTE*)"xyz";
	CHECK(on_server_file_contents_response(&context, &file_response) == CHANNEL_RC_OK,
	      "malformed remote range response handling failed");
	CHECK(capture.chunk_count == 3 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE &&
	          capture.chunk.data_length == 0,
	      "oversized remote range response was not rejected");

	memset(&file_request, 0, sizeof(file_request));
	file_request.size = (uint32_t)sizeof(file_request);
	file_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	file_request.stream_id = 54;
	file_request.list_index = 1;
	file_request.generation = generation;
	file_request.length = 4;
	CHECK(bridge_clipboard_request_remote_file(clipboard, &file_request) ==
	          REMOTE_RDP_STATUS_OK,
	      "outstanding request could not be created");

	memset(replacement_formats, 0, sizeof(replacement_formats));
	replacement_formats[0].formatId = CF_UNICODETEXT;
	memset(&replacement_list, 0, sizeof(replacement_list));
	replacement_list.common.msgType = CB_FORMAT_LIST;
	replacement_list.numFormats = 1;
	replacement_list.formats = replacement_formats;
	prior_chunks = capture.chunk_count;
	CHECK(on_server_format_list(&context, &replacement_list) == CHANNEL_RC_OK,
	      "replacement format list handling failed");
	CHECK(capture.chunk_count == prior_chunks + 1 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION &&
	          capture.chunk.stream_id == 54,
	      "new format list did not stale outstanding remote streams");
	CHECK(bridge_clipboard_get_generation(clipboard, &generation) ==
	          REMOTE_RDP_STATUS_OK &&
	          generation == 2,
	      "replacement format list did not advance generation");
	file_request.generation = 1;
	CHECK(bridge_clipboard_request_remote_file(clipboard, &file_request) ==
	          REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION,
	      "old generation file request was accepted");

	memset(&format_response, 0, sizeof(format_response));
	format_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	format_response.common.msgFlags = CB_RESPONSE_OK;
	format_response.common.dataLen = (UINT32)sizeof(replacement_text);
	format_response.requestedFormatData = (const BYTE*)replacement_text;
	CHECK(on_server_format_data_response(&context, &format_response) == CHANNEL_RC_OK,
	      "replacement text response handling failed");
	CHECK(capture.text_count == 2 && capture.text_generation == 2 &&
	          capture.text_status == REMOTE_RDP_STATUS_OK &&
	          capture.text_length == 3 && memcmp(capture.text, "New", 3) == 0,
	      "replacement text callback mismatch");
	CHECK(capture.files_count == 2 &&
	          capture.files_status == REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE,
	      "replacement format list did not clear the remote file callback");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_publication_rejection_and_reconnect(void)
{
	static const char first_text[] = "first";
	static const char rejected_text[] = "rejected";
	static const char replacement_text[] = "replacement";
	clipboard_capture capture;
	CliprdrClientContext context;
	CliprdrClientContext second_context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &context);
	remote_rdp_utf8_slice_v1 slice;
	CLIPRDR_FORMAT_DATA_REQUEST data_request;
	uint64_t revision = 0;
	uint64_t rejected_revision = 0;
	size_t publication_count = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	slice.data = (const uint8_t*)first_text;
	slice.length = sizeof(first_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "initial text publication failed");
	CHECK(bridge_clipboard_process(clipboard), "initial text publication was not sent");
	CHECK(send_format_list_response(&context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "initial text acknowledgement failed");
	CHECK(clipboard->local_content.valid &&
	          clipboard->local_content.revision == revision,
	      "initial text content was not committed");

	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	slice.data = (const uint8_t*)rejected_text;
	slice.length = sizeof(rejected_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &rejected_revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "rejected text publication failed");
	CHECK(rejected_revision == revision + 1,
	      "rejected text publication revision mismatch");
	CHECK(bridge_clipboard_process(clipboard), "rejected text publication was not sent");
	CHECK(send_format_list_response(&context, CB_RESPONSE_FAIL) == CHANNEL_RC_OK,
	      "rejected text acknowledgement failed");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_revision == rejected_revision &&
	          capture.publication_status ==
	              REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED,
	      "rejected publication status mismatch");
	CHECK(clipboard->local_content.valid &&
	          clipboard->local_content.revision == revision,
	      "rejected publication replaced the active local content");
	memset(&data_request, 0, sizeof(data_request));
	data_request.common.msgType = CB_FORMAT_DATA_REQUEST;
	data_request.requestedFormatId = CF_UNICODETEXT;
	CHECK(on_server_format_data_request(&context, &data_request) == CHANNEL_RC_OK,
	      "active text data request failed");
	CHECK(g_client.format_data_response_length ==
	          (sizeof(first_text) - 1u + 1u) * sizeof(WCHAR) &&
	          memcmp(g_client.format_data_response, L"first",
	                 sizeof(L"first")) == 0,
	      "rejected publication changed the active text data");

	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	slice.data = (const uint8_t*)replacement_text;
	slice.length = sizeof(replacement_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "disconnect publication failed");
	CHECK(bridge_clipboard_process(clipboard),
	      "disconnect publication was not sent before disconnect");
	bridge_clipboard_channel_disconnected(clipboard, &context);
	CHECK(capture.publication_count == 1 &&
	          capture.publication_status == REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE,
	      "disconnect did not fail the pending publication");
	CHECK(!clipboard->local_content.valid && !clipboard->ready,
	      "disconnect did not clear clipboard state");
	publication_count = capture.publication_count;
	CHECK(send_format_list_response(&context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "late acknowledgement failed");
	CHECK(capture.publication_count == publication_count,
	      "late acknowledgement after disconnect was applied");

	CHECK(make_channel_ready(clipboard, &capture, &second_context),
	      "clipboard reconnect failed");
	slice.data = (const uint8_t*)replacement_text;
	slice.length = sizeof(replacement_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "text publication after reconnect failed");
	CHECK(bridge_clipboard_process(clipboard),
	      "text publication after reconnect was not sent");
	CHECK(send_format_list_response(&second_context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "text acknowledgement after reconnect failed");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_status == REMOTE_RDP_STATUS_OK,
	      "text publication after reconnect was not committed");
	bridge_clipboard_channel_disconnected(clipboard, &context);
	CHECK(clipboard->channel == &second_context && clipboard->ready &&
	          clipboard->local_content.valid,
	      "stale channel disconnect affected the replacement channel");

	g_client.format_list_result = 1;
	memset(&capture, 0, sizeof(capture));
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "send-failure publication was rejected early");
	CHECK(bridge_clipboard_process(clipboard),
	      "send-failure publication was not attempted");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_status == REMOTE_RDP_STATUS_FREERDP_FAILED,
	      "format-list send failure was not surfaced");
	g_client.format_list_result = CHANNEL_RC_OK;
	CHECK(clipboard->local_content.valid,
	      "send failure cleared the previously active local content");

	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_stale_channel_publication_and_format_isolation(void)
{
	static const char base_text[] = "base";
	static const char pending_text[] = "pending";
	static const char replacement_text[] = "replacement";
	static const WCHAR stale_text[] = { L'X', L'\0' };
	static const WCHAR replacement_data[] = { L'N', L'e', L'w', L'\0' };
	char file_group_name[] = "FileGroupDescriptorW";
	char file_contents_name[] = "FileContents";
	clipboard_capture capture;
	CliprdrClientContext old_context;
	CliprdrClientContext new_context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &old_context);
	remote_rdp_utf8_slice_v1 slice;
	CLIPRDR_FORMAT_LIST_RESPONSE acknowledgement;
	CLIPRDR_FORMAT text_formats[1];
	CLIPRDR_FORMAT stale_formats[2];
	CLIPRDR_FORMAT_LIST text_list;
	CLIPRDR_FORMAT_LIST stale_list;
	CLIPRDR_FORMAT_DATA_REQUEST data_request;
	CLIPRDR_FORMAT_DATA_RESPONSE data_response;
	uint64_t base_revision = 0;
	uint64_t pending_revision = 0;
	uint64_t replacement_revision = 0;
	uint64_t generation = 0;
	uint64_t generation_before = 0;
	size_t request_count = 0;
	size_t request_head = 0;
	size_t remote_files_before = 0;
	uint32_t state_before = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	slice.data = (const uint8_t*)base_text;
	slice.length = sizeof(base_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &base_revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "base publication failed");
	CHECK(bridge_clipboard_process(clipboard), "base publication was not sent");
	CHECK(send_format_list_response(&old_context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "base publication acknowledgement failed");

	slice.data = (const uint8_t*)pending_text;
	slice.length = sizeof(pending_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &pending_revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "pending publication failed");
	CHECK(bridge_clipboard_process(clipboard), "pending publication was not sent");
	CHECK(clipboard->publication.busy && clipboard->publication.awaiting_response,
	      "pending publication was not awaiting a response");
	bridge_clipboard_channel_disconnected(clipboard, &old_context);
	CHECK(clipboard->channel == NULL && !clipboard->ready,
	      "old channel disconnect did not clear the channel");

	initialize_context(&new_context);
	bridge_clipboard_channel_connected(clipboard, &new_context);
	CHECK(clipboard->channel == &new_context && !clipboard->ready,
	      "replacement channel did not start unavailable");

	CHECK(on_monitor_ready(&new_context, NULL) == CHANNEL_RC_OK,
	      "replacement channel did not become ready");
	slice.data = (const uint8_t*)replacement_text;
	slice.length = sizeof(replacement_text) - 1u;
	CHECK(bridge_clipboard_publish_text(clipboard, &slice, &replacement_revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement publication failed");
	CHECK(bridge_clipboard_process(clipboard),
	      "replacement publication was not sent");
	CHECK(clipboard->publication.busy && clipboard->publication.awaiting_response,
	      "replacement publication was not awaiting a response");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	memset(&acknowledgement, 0, sizeof(acknowledgement));
	acknowledgement.common.msgType = CB_FORMAT_LIST_RESPONSE;
	acknowledgement.common.msgFlags = CB_RESPONSE_OK;
	CHECK(old_context.ServerFormatListResponse != NULL,
	      "old format-list response callback was not installed");
	CHECK(old_context.ServerFormatListResponse(&old_context, &acknowledgement) ==
	          CHANNEL_RC_OK,
	      "stale acknowledgement callback failed");
	CHECK(capture.publication_count == 0,
	      "stale acknowledgement completed the replacement publication");
	CHECK(clipboard->publication.busy && clipboard->publication.awaiting_response,
	      "stale acknowledgement cleared replacement publication state");
	CHECK(!clipboard->local_content.valid,
	      "stale acknowledgement committed replacement content");

	CHECK(send_format_list_response(&new_context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "replacement acknowledgement failed");
	CHECK(capture.publication_count == 1 &&
	          capture.publication_revision == replacement_revision &&
	          capture.publication_status == REMOTE_RDP_STATUS_OK,
	      "replacement acknowledgement was not surfaced");
	CHECK(clipboard->local_content.valid &&
	          clipboard->local_content.revision == replacement_revision,
	      "replacement acknowledgement did not commit content");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	state_before = clipboard->state;
	CHECK(old_context.MonitorReady != NULL, "old monitor callback was not installed");
	CHECK(old_context.MonitorReady(&old_context, NULL) == CHANNEL_RC_OK,
	      "stale monitor-ready callback failed");
	CHECK(clipboard->state == state_before && capture.state_count == 0 &&
	          g_client.format_list_calls == 0,
	      "stale monitor-ready callback changed the replacement channel");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	memset(&data_request, 0, sizeof(data_request));
	data_request.common.msgType = CB_FORMAT_DATA_REQUEST;
	data_request.requestedFormatId = CF_UNICODETEXT;
	CHECK(old_context.ServerFormatDataRequest != NULL,
	      "old format-data-request callback was not installed");
	CHECK(old_context.ServerFormatDataRequest(&old_context, &data_request) ==
	          CHANNEL_RC_OK,
	      "stale format-data-request callback failed");
	CHECK(g_client.format_data_response_count == 0,
	      "stale format-data-request produced a response");

	memset(text_formats, 0, sizeof(text_formats));
	text_formats[0].formatId = CF_UNICODETEXT;
	memset(&text_list, 0, sizeof(text_list));
	text_list.common.msgType = CB_FORMAT_LIST;
	text_list.numFormats = 1;
	text_list.formats = text_formats;
	CHECK(on_server_format_list(&new_context, &text_list) == CHANNEL_RC_OK,
	      "replacement format list failed");
	CHECK(bridge_clipboard_get_generation(clipboard, &generation) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement generation could not be read");
	generation_before = generation;
	request_count = clipboard->format_request_count;
	request_head = clipboard->format_request_head;
	remote_files_before = clipboard->remote_files.count;

	memset(stale_formats, 0, sizeof(stale_formats));
	stale_formats[0].formatId = 0xC101;
	stale_formats[0].formatName = file_group_name;
	stale_formats[1].formatId = 0xC102;
	stale_formats[1].formatName = file_contents_name;
	memset(&stale_list, 0, sizeof(stale_list));
	stale_list.common.msgType = CB_FORMAT_LIST;
	stale_list.numFormats = 2;
	stale_list.formats = stale_formats;
	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	CHECK(old_context.ServerFormatList != NULL,
	      "old format-list callback was not installed");
	CHECK(old_context.ServerFormatList(&old_context, &stale_list) == CHANNEL_RC_OK,
	      "stale format-list callback failed");
	CHECK(bridge_clipboard_get_generation(clipboard, &generation) ==
	          REMOTE_RDP_STATUS_OK &&
	          generation == generation_before &&
	          clipboard->format_request_count == request_count &&
	          clipboard->format_request_head == request_head &&
	          clipboard->remote_files.count == remote_files_before,
	      "stale format list changed replacement state");
	CHECK(capture.text_count == 0 && capture.files_count == 0 &&
	          capture.state_count == 0 &&
	          g_client.format_list_response_count == 0 &&
	          g_client.format_data_request_count == 0,
	      "stale format list produced callbacks or channel output");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	memset(&data_response, 0, sizeof(data_response));
	data_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	data_response.common.msgFlags = CB_RESPONSE_OK;
	data_response.common.dataLen = (UINT32)sizeof(stale_text);
	data_response.requestedFormatData = (const BYTE*)stale_text;
	CHECK(old_context.ServerFormatDataResponse != NULL,
	      "old format-data-response callback was not installed");
	CHECK(old_context.ServerFormatDataResponse(&old_context, &data_response) ==
	          CHANNEL_RC_OK,
	      "stale format-data-response callback failed");
	CHECK(capture.text_count == 0 &&
	          clipboard->format_request_count == request_count,
	      "stale format data response consumed replacement request state");

	memset(&data_response, 0, sizeof(data_response));
	data_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	data_response.common.msgFlags = CB_RESPONSE_OK;
	data_response.common.dataLen = (UINT32)sizeof(replacement_data);
	data_response.requestedFormatData = (const BYTE*)replacement_data;
	CHECK(on_server_format_data_response(&new_context, &data_response) ==
	          CHANNEL_RC_OK,
	      "replacement format data response failed");
	CHECK(capture.text_count == 1 && capture.text_generation == generation_before &&
	          capture.text_status == REMOTE_RDP_STATUS_OK &&
	          capture.text_length == 3 && memcmp(capture.text, "New", 3) == 0 &&
	          clipboard->format_request_count == 0,
	      "replacement format data response was not applied");

	old_context.custom = NULL;
	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_stale_channel_file_contents_and_custom_ownership(void)
{
	static const char folder_name[] = "folder";
	static const char local_file_name[] = "folder\\note.txt";
	static const uint8_t local_file_data[] = "abcd";
	static const char remote_data[] = "good";
	char file_group_name[] = "FileGroupDescriptorW";
	char file_contents_name[] = "FileContents";
	remote_rdp_clipboard_publish_file_v1 files[2];
	remote_rdp_clipboard_local_file_response_v1 local_response;
	remote_rdp_clipboard_file_contents_request_v1 remote_request;
	CLIPRDR_FILE_CONTENTS_REQUEST file_request;
	CLIPRDR_FILE_CONTENTS_RESPONSE file_response;
	CLIPRDR_FORMAT formats[2];
	CLIPRDR_FORMAT_LIST format_list;
	CLIPRDR_FORMAT_DATA_RESPONSE descriptor_response;
	FILEDESCRIPTORW descriptor;
	BYTE* serialized = NULL;
	UINT32 serialized_length = 0;
	clipboard_capture capture;
	CliprdrClientContext old_context;
	CliprdrClientContext new_context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &old_context);
	uint64_t revision = 0;
	uint64_t generation = 0;
	size_t local_streams_before = 0;
	size_t remote_streams_before = 0;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	bridge_clipboard_channel_disconnected(clipboard, &old_context);
	CHECK(make_channel_ready(clipboard, &capture, &new_context),
	      "replacement channel setup failed");

	files[0] = published_file(folder_name, 0, REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY);
	files[1] = published_file(local_file_name, sizeof(local_file_data) - 1u,
	                          REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN);
	CHECK(bridge_clipboard_publish_files(clipboard, files, 2, &revision) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement file publication failed");
	CHECK(bridge_clipboard_process(clipboard),
	      "replacement file publication was not sent");
	CHECK(send_format_list_response(&new_context, CB_RESPONSE_OK) == CHANNEL_RC_OK,
	      "replacement file acknowledgement failed");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	reset_client_capture();
	local_streams_before = active_local_stream_count(clipboard);
	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 201;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_SIZE;
	file_request.cbRequested = (UINT32)sizeof(uint64_t);
	CHECK(old_context.ServerFileContentsRequest != NULL,
	      "old file-contents-request callback was not installed");
	CHECK(old_context.ServerFileContentsRequest(&old_context, &file_request) ==
	          CHANNEL_RC_OK,
	      "stale file contents request callback failed");
	CHECK(capture.local_request_count == 0 &&
	          active_local_stream_count(clipboard) == local_streams_before &&
	          g_client.file_response_count == 0,
	      "stale file contents request changed replacement local state");

	memset(&file_request, 0, sizeof(file_request));
	file_request.streamId = 202;
	file_request.listIndex = 1;
	file_request.dwFlags = FILECONTENTS_RANGE;
	file_request.nPositionLow = 1;
	file_request.cbRequested = 2;
	CHECK(on_server_file_contents_request(&new_context, &file_request) ==
	          CHANNEL_RC_OK,
	      "replacement local file request failed");
	CHECK(capture.local_request_count == 1 &&
	          capture.local_request.generation == revision &&
	          capture.local_request.stream_id == 202,
	      "replacement local file request callback mismatch");
	memset(&local_response, 0, sizeof(local_response));
	local_response.size = (uint32_t)sizeof(local_response);
	local_response.status = REMOTE_RDP_STATUS_OK;
	local_response.generation = revision;
	local_response.stream_id = 202;
	local_response.file_size = sizeof(local_file_data) - 1u;
	local_response.data = local_file_data + 1;
	local_response.data_length = 2;
	CHECK(bridge_clipboard_respond_local_file(clipboard, &local_response) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement local file response was rejected");
	CHECK(bridge_clipboard_process(clipboard),
	      "replacement local file response was not sent");
	CHECK(g_client.file_response_count == 1 &&
	          g_client.file_response_stream_id == 202 &&
	          g_client.file_response_flags == CB_RESPONSE_OK &&
	          g_client.file_response_length == 2 &&
	          memcmp(g_client.file_response_data, "bc", 2) == 0,
	      "replacement local file response mismatch");

	memset(formats, 0, sizeof(formats));
	formats[0].formatId = 0xC201;
	formats[0].formatName = file_group_name;
	formats[1].formatId = 0xC202;
	formats[1].formatName = file_contents_name;
	memset(&format_list, 0, sizeof(format_list));
	format_list.common.msgType = CB_FORMAT_LIST;
	format_list.numFormats = 2;
	format_list.formats = formats;
	CHECK(on_server_format_list(&new_context, &format_list) == CHANNEL_RC_OK,
	      "replacement remote file format list failed");
	CHECK(bridge_clipboard_get_generation(clipboard, &generation) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement remote generation could not be read");

	memset(&descriptor, 0, sizeof(descriptor));
	descriptor.dwFlags = (DWORD)(FD_ATTRIBUTES | FD_FILESIZE | FD_UNICODE);
	descriptor.dwFileAttributes = FILE_ATTRIBUTE_NORMAL;
	descriptor.nFileSizeLow = (DWORD)strlen(remote_data);
	wmemcpy(descriptor.cFileName, L"remote.bin", wcslen(L"remote.bin") + 1u);
	CHECK(cliprdr_serialize_file_list_ex(CB_STREAM_FILECLIP_ENABLED, &descriptor, 1,
	                                     &serialized, &serialized_length) ==
	          ERROR_SUCCESS,
	      "replacement remote descriptor serialization failed");
	memset(&descriptor_response, 0, sizeof(descriptor_response));
	descriptor_response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	descriptor_response.common.msgFlags = CB_RESPONSE_OK;
	descriptor_response.common.dataLen = serialized_length;
	descriptor_response.requestedFormatData = serialized;
	memset(&capture, 0, sizeof(capture));
	CHECK(on_server_format_data_response(&new_context, &descriptor_response) ==
	          CHANNEL_RC_OK,
	      "replacement remote descriptor response failed");
	free(serialized);
	serialized = NULL;
	CHECK(capture.files_count == 1 && capture.file_result_count == 1 &&
	          capture.files_status == REMOTE_RDP_STATUS_OK &&
	          capture.files[0].file_size == strlen(remote_data),
	      "replacement remote descriptor callback mismatch");

	memset(&remote_request, 0, sizeof(remote_request));
	remote_request.size = (uint32_t)sizeof(remote_request);
	remote_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	remote_request.stream_id = 301;
	remote_request.list_index = 0;
	remote_request.generation = generation;
	remote_request.offset = 0;
	remote_request.length = (uint32_t)strlen(remote_data);
	CHECK(bridge_clipboard_request_remote_file(clipboard, &remote_request) ==
	          REMOTE_RDP_STATUS_OK,
	      "replacement remote file request was rejected");
	CHECK(bridge_clipboard_process(clipboard),
	      "replacement remote file request was not sent");
	CHECK(g_client.file_request_count == 1 &&
	          g_client.file_requests[0].streamId == 301,
	      "replacement remote file request mismatch");
	remote_streams_before = active_remote_stream_count(clipboard);
	CHECK(remote_streams_before == 1,
	      "replacement remote file request did not create a stream");

	old_context.custom = clipboard;
	memset(&capture, 0, sizeof(capture));
	memset(&file_response, 0, sizeof(file_response));
	file_response.common.msgType = CB_FILECONTENTS_RESPONSE;
	file_response.common.msgFlags = CB_RESPONSE_OK;
	file_response.streamId = 301;
	file_response.cbRequested = (UINT32)strlen(remote_data);
	file_response.requestedData = (const BYTE*)"evil";
	CHECK(old_context.ServerFileContentsResponse != NULL,
	      "old file-contents-response callback was not installed");
	CHECK(old_context.ServerFileContentsResponse(&old_context, &file_response) ==
	          CHANNEL_RC_OK,
	      "stale file contents response callback failed");
	CHECK(capture.chunk_count == 0 &&
	          active_remote_stream_count(clipboard) == remote_streams_before,
	      "stale file contents response completed replacement stream");

	memset(&file_response, 0, sizeof(file_response));
	file_response.common.msgType = CB_FILECONTENTS_RESPONSE;
	file_response.common.msgFlags = CB_RESPONSE_OK;
	file_response.streamId = 301;
	file_response.cbRequested = (UINT32)strlen(remote_data);
	file_response.requestedData = (const BYTE*)remote_data;
	CHECK(on_server_file_contents_response(&new_context, &file_response) ==
	          CHANNEL_RC_OK,
	      "replacement remote file response failed");
	CHECK(capture.chunk_count == 1 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_OK &&
	          capture.chunk.data_length == strlen(remote_data) &&
	          memcmp(capture.chunk_data, remote_data, strlen(remote_data)) == 0 &&
	          active_remote_stream_count(clipboard) == 0,
	      "replacement remote file response mismatch");

	old_context.custom = NULL;
	bridge_clipboard_free(clipboard);
	return 0;
}

static int test_channel_custom_ownership(void)
{
	clipboard_capture first_capture;
	clipboard_capture second_capture;
	CliprdrClientContext context;
	CliprdrClientContext next_context;
	bridge_clipboard* first = create_ready_clipboard(&first_capture, &context);
	bridge_clipboard* third;
	bridge_clipboard* second;

	CHECK(first != NULL && context.custom == first,
	      "first clipboard did not own the channel context");
	second = create_ready_clipboard(&second_capture, &context);
	CHECK(second != NULL && context.custom == second,
	      "replacement clipboard did not own the channel context");

	bridge_clipboard_channel_disconnected(first, &context);
	CHECK(context.custom == second && second->ready && second->channel == &context,
	      "stale clipboard disconnect cleared the replacement ownership");

	bridge_clipboard_session_finished(second, REMOTE_RDP_STATUS_CANCELLED);
	CHECK(context.custom == NULL,
	      "finished clipboard did not release channel ownership");
	bridge_clipboard_free(second);
	bridge_clipboard_free(first);

	third = create_ready_clipboard(&second_capture, &context);
	CHECK(third != NULL && context.custom == third,
	      "third clipboard did not own the channel context");
	initialize_context(&next_context);
	bridge_clipboard_channel_connected(third, &next_context);
	CHECK(context.custom == NULL && next_context.custom == third &&
	          third->channel == &next_context,
	      "channel replacement did not transfer context ownership");
	bridge_clipboard_free(third);
	CHECK(next_context.custom == NULL,
	      "free did not release replacement channel ownership");
	return 0;
}

static int test_cancel_generation_isolation(void)
{
	clipboard_capture capture;
	CliprdrClientContext context;
	bridge_clipboard* clipboard = create_ready_clipboard(&capture, &context);
	remote_rdp_clipboard_cancel_v1 cancel;

	CHECK(clipboard != NULL, "ready clipboard creation failed");
	memset(clipboard->remote_streams, 0, sizeof(clipboard->remote_streams));
	memset(clipboard->local_streams, 0, sizeof(clipboard->local_streams));
	clipboard->remote_streams[0].active = true;
	clipboard->remote_streams[0].sent = true;
	clipboard->remote_streams[0].generation = 4;
	clipboard->remote_streams[0].stream_id = 71;
	clipboard->remote_streams[0].file_size = 10;
	clipboard->remote_streams[1].active = true;
	clipboard->remote_streams[1].sent = true;
	clipboard->remote_streams[1].generation = 5;
	clipboard->remote_streams[1].stream_id = 72;
	clipboard->remote_streams[1].file_size = 10;
	clipboard->local_streams[0].active = true;
	clipboard->local_streams[0].generation = 6;
	clipboard->local_streams[0].stream_id = 73;
	clipboard->local_streams[1].active = true;
	clipboard->local_streams[1].generation = 7;
	clipboard->local_streams[1].stream_id = 74;

	memset(&cancel, 0, sizeof(cancel));
	cancel.size = (uint32_t)sizeof(cancel);
	cancel.generation = 99;
	cancel.stream_id = 73;
	CHECK(bridge_clipboard_cancel_file_contents(clipboard, &cancel) ==
	          REMOTE_RDP_STATUS_OK,
	      "stale cancellation was rejected");
	(void)bridge_clipboard_process(clipboard);
	CHECK(clipboard->local_streams[0].active && g_client.file_response_count == 0,
	      "stale cancellation cleared a current local stream");

	memset(&cancel, 0, sizeof(cancel));
	cancel.size = (uint32_t)sizeof(cancel);
	cancel.generation = 6;
	cancel.stream_id = 73;
	CHECK(bridge_clipboard_cancel_file_contents(clipboard, &cancel) ==
	          REMOTE_RDP_STATUS_OK,
	      "local stream cancellation was rejected");
	CHECK(bridge_clipboard_process(clipboard),
	      "local stream cancellation did not write a response");
	CHECK(!clipboard->local_streams[0].active && clipboard->local_streams[1].active,
	      "local stream cancellation crossed generations");
	CHECK(g_client.file_response_count == 1 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 73,
	      "local stream cancellation response mismatch");

	memset(&cancel, 0, sizeof(cancel));
	cancel.size = (uint32_t)sizeof(cancel);
	cancel.flags = REMOTE_RDP_CLIPBOARD_CANCEL_ALL;
	cancel.generation = 5;
	CHECK(bridge_clipboard_cancel_file_contents(clipboard, &cancel) ==
	          REMOTE_RDP_STATUS_OK,
	      "remote generation cancellation was rejected");
	(void)bridge_clipboard_process(clipboard);
	CHECK(capture.chunk_count == 1 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_CANCELLED &&
	          capture.chunk.generation == 5 && capture.chunk.stream_id == 72,
	      "remote generation cancellation callback mismatch");
	CHECK(clipboard->remote_streams[0].active && clipboard->local_streams[1].active,
	      "remote generation cancellation crossed generations");

	memset(&cancel, 0, sizeof(cancel));
	cancel.size = (uint32_t)sizeof(cancel);
	cancel.flags = REMOTE_RDP_CLIPBOARD_CANCEL_ALL;
	CHECK(bridge_clipboard_cancel_file_contents(clipboard, &cancel) ==
	          REMOTE_RDP_STATUS_OK,
	      "cancel-all was rejected");
	CHECK(bridge_clipboard_process(clipboard), "cancel-all did not complete");
	CHECK(!clipboard->remote_streams[0].active && !clipboard->local_streams[1].active,
	      "cancel-all left active streams");
	CHECK(capture.chunk_count == 2 &&
	          capture.chunk.status == REMOTE_RDP_STATUS_CANCELLED &&
	          capture.chunk.stream_id == 71,
	      "cancel-all remote callback mismatch");
	CHECK(g_client.file_response_count == 2 &&
	          g_client.file_response_flags == CB_RESPONSE_FAIL &&
	          g_client.file_response_stream_id == 74,
	      "cancel-all local response mismatch");

	bridge_clipboard_free(clipboard);
	return 0;
}

int main(void)
{
	if (test_local_zero_length_range() != 0)
		return 1;
	if (test_remote_size_updates_entry() != 0)
		return 1;
	if (test_local_text_round_trip() != 0)
		return 1;
	if (test_local_files_round_trip() != 0)
		return 1;
	if (test_remote_format_list_and_file_round_trip() != 0)
		return 1;
	if (test_publication_rejection_and_reconnect() != 0)
		return 1;
	if (test_stale_channel_publication_and_format_isolation() != 0)
		return 1;
	if (test_stale_channel_file_contents_and_custom_ownership() != 0)
		return 1;
	if (test_channel_custom_ownership() != 0)
		return 1;
	if (test_cancel_generation_isolation() != 0)
		return 1;

	printf("result=pass\n");
	return 0;
}
