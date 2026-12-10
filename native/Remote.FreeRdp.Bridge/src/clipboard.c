#include "clipboard_internal.h"

#include <freerdp/channels/cliprdr.h>
#include <freerdp/utils/cliprdr_utils.h>

#include <windows.h>

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#define CLIPBOARD_FORMAT_TEXT 1u
#define CLIPBOARD_FORMAT_FILES 2u

#define CLIPBOARD_INVALID_STREAM_ID 0u

static char g_file_group_descriptor_name[] = "FileGroupDescriptorW";
static char g_file_contents_name[] = "FileContents";

typedef struct clipboard_local_file
{
	uint64_t size;
	bool directory;
} clipboard_local_file;

typedef struct clipboard_local_content
{
	bool valid;
	uint64_t revision;
	uint32_t file_count;
	clipboard_local_file* files;
	uint8_t* text_utf16;
	size_t text_length;
	uint8_t* file_descriptor;
	uint32_t file_descriptor_length;
} clipboard_local_content;

typedef struct clipboard_publication
{
	bool busy;
	bool awaiting_response;
	uint64_t revision;
	clipboard_local_content content;
} clipboard_publication;

typedef struct clipboard_format_request
{
	uint64_t generation;
	uint32_t kind;
} clipboard_format_request;

typedef struct clipboard_local_stream
{
	bool active;
	bool response_ready;
	bool response_failed;
	uint64_t generation;
	uint64_t offset;
	uint64_t file_size;
	uint32_t stream_id;
	uint32_t requested_length;
	uint8_t* response_data;
	size_t response_length;
} clipboard_local_stream;

typedef struct clipboard_remote_stream
{
	bool active;
	bool sent;
	uint64_t generation;
	uint64_t offset;
	uint64_t file_size;
	uint32_t stream_id;
	uint32_t list_index;
	uint32_t flags;
	uint32_t length;
} clipboard_remote_stream;

typedef struct clipboard_remote_files
{
	remote_rdp_clipboard_file_v1* entries;
	uint8_t** names;
	uint32_t count;
} clipboard_remote_files;

typedef struct clipboard_cancel_command
{
	uint64_t generation;
	uint32_t stream_id;
	uint32_t cancel_all;
} clipboard_cancel_command;

struct bridge_clipboard
{
	CRITICAL_SECTION lock;
	remote_rdp_clipboard_callbacks_v1 callbacks;
	bool callbacks_registered;
	bool started;
	bool finished;
	bool ready;
	bool capabilities_sent;
	uint32_t state;
	CliprdrClientContext* channel;

	uint32_t file_group_descriptor_format_id;
	uint32_t file_contents_format_id;
	uint32_t remote_file_group_descriptor_format_id;
	uint32_t remote_file_contents_format_id;
	uint64_t remote_generation;
	uint64_t local_revision;

	clipboard_publication publication;
	clipboard_local_content local_content;
	clipboard_remote_files remote_files;

	clipboard_format_request format_requests[2];
	size_t format_request_head;
	size_t format_request_count;

	clipboard_remote_stream remote_streams[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	clipboard_local_stream local_streams[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];

	clipboard_cancel_command cancellations[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	size_t cancel_head;
	size_t cancel_count;
};

static bool clipboard_context_is_current_locked(const bridge_clipboard* clipboard,
                                                const CliprdrClientContext* context)
{
	return clipboard != NULL && context != NULL && clipboard->channel == context;
}

static bool utf8_bytes_valid(const uint8_t* data, size_t length)
{
	size_t index = 0;

	if (data == NULL)
		return false;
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

static bool utf8_to_wide(const uint8_t* text, size_t length, WCHAR** output)
{
	WCHAR* wide = NULL;
	int wide_length = 0;
	int converted = 0;

	*output = NULL;
	if (text == NULL || length == 0 || length > (size_t)INT_MAX)
		return false;
	wide_length =
	    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, (const char*)text, (int)length, NULL, 0);
	if (wide_length <= 0 || (size_t)wide_length > (SIZE_MAX / sizeof(WCHAR)) - 1u)
		return false;
	wide = (WCHAR*)calloc((size_t)wide_length + 1u, sizeof(WCHAR));
	if (wide == NULL)
		return false;
	converted = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, (const char*)text,
	                                (int)length, wide, wide_length);
	if (converted != wide_length)
	{
		free(wide);
		return false;
	}
	wide[wide_length] = L'\0';
	*output = wide;
	return true;
}

static bool wide_to_utf8(const WCHAR* text, size_t length, uint8_t** output,
                         size_t* output_length)
{
	uint8_t* utf8 = NULL;
	int utf8_length = 0;
	int converted = 0;

	*output = NULL;
	*output_length = 0;
	if (text == NULL || length == 0 || length > (size_t)INT_MAX)
		return false;
	utf8_length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, (int)length, NULL, 0,
	                                  NULL, NULL);
	if (utf8_length <= 0)
		return false;
	utf8 = (uint8_t*)malloc((size_t)utf8_length);
	if (utf8 == NULL)
		return false;
	converted = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text, (int)length,
	                                (char*)utf8, utf8_length, NULL, NULL);
	if (converted != utf8_length)
	{
		free(utf8);
		return false;
	}
	*output = utf8;
	*output_length = (size_t)utf8_length;
	return true;
}

static size_t wide_length_bounded(const WCHAR* text, size_t capacity)
{
	size_t length = 0;

	while (length < capacity && text[length] != L'\0')
		length++;
	return length;
}

static bool wide_equals_ascii_ci(const WCHAR* text, size_t length, const char* ascii)
{
	size_t index = 0;
	const size_t ascii_length = strlen(ascii);

	if (length != ascii_length)
		return false;
	for (index = 0; index < length; index++)
	{
		WCHAR value = text[index];

		if (value >= L'a' && value <= L'z')
			value = (WCHAR)(value - L'a' + L'A');
		if (value >= L'A' && value <= L'Z')
			value = (WCHAR)(value - L'A' + 'A');
		if (value != (WCHAR)(unsigned char)ascii[index])
			return false;
	}
	return true;
}

static bool reserved_device_component(const WCHAR* component, size_t length)
{
	size_t stem_length = length;
	size_t index = 0;
	WCHAR stem[9] = { 0 };

	while (stem_length > 0 &&
	       (component[stem_length - 1u] == L' ' || component[stem_length - 1u] == L'.'))
		stem_length--;
	for (index = 0; index < stem_length; index++)
	{
		if (component[index] == L'.')
		{
			stem_length = index;
			break;
		}
	}
	while (stem_length > 0 &&
	       (component[stem_length - 1u] == L' ' || component[stem_length - 1u] == L'.'))
		stem_length--;
	if (stem_length == 0 || stem_length >= sizeof(stem) / sizeof(stem[0]))
		return false;

	for (index = 0; index < stem_length; index++)
	{
		WCHAR value = component[index];

		if (value >= L'a' && value <= L'z')
			value = (WCHAR)(value - L'a' + L'A');
		stem[index] = value;
	}
	stem[stem_length] = L'\0';

	if (wide_equals_ascii_ci(stem, stem_length, "CON") ||
	    wide_equals_ascii_ci(stem, stem_length, "PRN") ||
	    wide_equals_ascii_ci(stem, stem_length, "AUX") ||
	    wide_equals_ascii_ci(stem, stem_length, "NUL") ||
	    wide_equals_ascii_ci(stem, stem_length, "CONIN$") ||
	    wide_equals_ascii_ci(stem, stem_length, "CONOUT$") ||
	    wide_equals_ascii_ci(stem, stem_length, "CLOCK$"))
		return true;
	if (stem_length == 4 && stem[3] >= L'1' && stem[3] <= L'9' &&
	    ((stem[0] == L'C' && stem[1] == L'O' && stem[2] == L'M') ||
	     (stem[0] == L'L' && stem[1] == L'P' && stem[2] == L'T')))
		return true;
	return false;
}

static bool normalize_relative_path(const WCHAR* source, WCHAR* normalized,
                                    size_t normalized_capacity)
{
	const size_t source_length =
	    wide_length_bounded(source, REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS);
	size_t component_start = 0;
	size_t index = 0;

	if (source_length == 0 || source_length >= normalized_capacity ||
	    source_length >= REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS)
		return false;
	if (source[0] == L'\\' || source[0] == L'/')
		return false;

	for (index = 0; index <= source_length; index++)
	{
		const WCHAR original = index < source_length ? source[index] : L'\0';
		WCHAR value = original;

		if (original == L'/')
			value = L'\\';
		if (value == L'\0' || value == L'\\')
		{
			const size_t component_length = index - component_start;

			if (component_length == 0)
				return false;
			if ((component_length == 1 && source[component_start] == L'.') ||
			    (component_length == 2 && source[component_start] == L'.' &&
			     source[component_start + 1u] == L'.'))
				return false;
			if (source[index - 1u] == L' ' || source[index - 1u] == L'.')
				return false;
			if (reserved_device_component(&source[component_start], component_length))
				return false;
			if (value == L'\0')
				break;
			normalized[index] = L'\\';
			component_start = index + 1u;
			continue;
		}
		if (value < 0x20 || value == L':' || value == L'*' || value == L'?' ||
		    value == L'"' || value == L'<' || value == L'>' || value == L'|')
			return false;
		normalized[index] = value;
	}

	normalized[source_length] = L'\0';
	return true;
}

static void clear_local_content(clipboard_local_content* content)
{
	free(content->files);
	free(content->text_utf16);
	free(content->file_descriptor);
	memset(content, 0, sizeof(*content));
}

static bool clone_local_content(const clipboard_local_content* source,
                                clipboard_local_content* copy)
{
	memset(copy, 0, sizeof(*copy));
	if (!source->valid)
		return false;

	copy->valid = true;
	copy->revision = source->revision;
	if (source->file_count > 0)
	{
		if (source->files == NULL ||
		    source->file_count > REMOTE_RDP_CLIPBOARD_MAX_FILE_COUNT)
			return false;
		copy->files =
		    (clipboard_local_file*)malloc(source->file_count * sizeof(copy->files[0]));
		if (copy->files == NULL)
			goto fail;
		memcpy(copy->files, source->files,
		       source->file_count * sizeof(copy->files[0]));
		copy->file_count = source->file_count;
	}
	if (source->text_utf16 != NULL)
	{
		if (source->text_length == 0)
			goto fail;
		copy->text_utf16 = (uint8_t*)malloc(source->text_length);
		if (copy->text_utf16 == NULL)
			goto fail;
		memcpy(copy->text_utf16, source->text_utf16, source->text_length);
		copy->text_length = source->text_length;
	}
	if (source->file_descriptor != NULL)
	{
		if (source->file_descriptor_length == 0)
			goto fail;
		copy->file_descriptor = (uint8_t*)malloc(source->file_descriptor_length);
		if (copy->file_descriptor == NULL)
			goto fail;
		memcpy(copy->file_descriptor, source->file_descriptor,
		       source->file_descriptor_length);
		copy->file_descriptor_length = source->file_descriptor_length;
	}
	return true;

fail:
	clear_local_content(copy);
	return false;
}

static void clear_remote_files(clipboard_remote_files* files)
{
	uint32_t index = 0;

	for (index = 0; index < files->count; index++)
		free(files->names[index]);
	free(files->names);
	free(files->entries);
	memset(files, 0, sizeof(*files));
}

static bool clone_remote_files(const clipboard_remote_files* source,
                               clipboard_remote_files* copy)
{
	uint32_t index = 0;

	memset(copy, 0, sizeof(*copy));
	if (source->count == 0)
		return true;
	copy->entries = (remote_rdp_clipboard_file_v1*)calloc(
	    source->count, sizeof(copy->entries[0]));
	copy->names = (uint8_t**)calloc(source->count, sizeof(copy->names[0]));
	if (copy->entries == NULL || copy->names == NULL)
		goto fail;

	for (index = 0; index < source->count; index++)
	{
		const remote_rdp_clipboard_file_v1* entry = &source->entries[index];
		uint8_t* name = NULL;

		if (entry->name == NULL || entry->name_length == 0 ||
		    entry->name_length > REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES)
			goto fail;
		name = (uint8_t*)malloc(entry->name_length);
		if (name == NULL)
			goto fail;
		memcpy(name, entry->name, entry->name_length);
		copy->entries[index] = *entry;
		copy->entries[index].name = name;
		copy->names[index] = name;
	}
	copy->count = source->count;
	return true;

fail:
	if (copy->names != NULL)
		copy->count = source->count;
	clear_remote_files(copy);
	return false;
}

static void clear_local_stream(clipboard_local_stream* stream)
{
	free(stream->response_data);
	memset(stream, 0, sizeof(*stream));
}

static void clear_cancellations(bridge_clipboard* clipboard)
{
	clipboard->cancel_head = 0;
	clipboard->cancel_count = 0;
}

static void reset_format_requests(bridge_clipboard* clipboard)
{
	clipboard->format_request_head = 0;
	clipboard->format_request_count = 0;
	memset(clipboard->format_requests, 0, sizeof(clipboard->format_requests));
}

static void emit_state(bridge_clipboard* clipboard, uint32_t state)
{
	if (clipboard->callbacks.state != NULL)
		clipboard->callbacks.state(clipboard->callbacks.user, state);
}

static void emit_publication(bridge_clipboard* clipboard, uint64_t revision, int32_t status)
{
	if (clipboard->callbacks.publication != NULL)
		clipboard->callbacks.publication(clipboard->callbacks.user, revision, status);
}

static void emit_text(bridge_clipboard* clipboard, uint64_t generation, const uint8_t* text,
                      size_t length, int32_t status)
{
	if (clipboard->callbacks.text != NULL)
		clipboard->callbacks.text(clipboard->callbacks.user, generation, text, length, status);
}

static void emit_files(bridge_clipboard* clipboard, uint64_t generation,
                       const remote_rdp_clipboard_file_v1* files, uint32_t count,
                       int32_t status)
{
	if (clipboard->callbacks.files != NULL)
		clipboard->callbacks.files(clipboard->callbacks.user, generation, files, count, status);
}

static void emit_local_file_request(bridge_clipboard* clipboard,
                                    const remote_rdp_clipboard_file_contents_request_v1* request)
{
	if (clipboard->callbacks.local_file_request != NULL)
		clipboard->callbacks.local_file_request(clipboard->callbacks.user, request);
}

static void emit_remote_chunk(bridge_clipboard* clipboard,
                              const remote_rdp_clipboard_remote_file_chunk_v1* chunk)
{
	if (clipboard->callbacks.remote_file_contents != NULL)
		clipboard->callbacks.remote_file_contents(clipboard->callbacks.user, chunk);
}

static void fail_remote_streams(bridge_clipboard* clipboard, clipboard_remote_stream* failed,
                                size_t failed_count, int32_t status)
{
	size_t index = 0;

	for (index = 0; index < failed_count; index++)
	{
		remote_rdp_clipboard_remote_file_chunk_v1 chunk;

		memset(&chunk, 0, sizeof(chunk));
		chunk.size = (uint32_t)sizeof(chunk);
		chunk.status = status;
		chunk.generation = failed[index].generation;
		chunk.stream_id = failed[index].stream_id;
		chunk.list_index = failed[index].list_index;
		chunk.offset = failed[index].offset;
		chunk.file_size = failed[index].file_size;
		emit_remote_chunk(clipboard, &chunk);
	}
}

static size_t take_remote_streams_locked(bridge_clipboard* clipboard, uint64_t generation,
                                         uint32_t stream_id, bool use_stream_id,
                                         bool require_sent,
                                         clipboard_remote_stream* output, size_t capacity)
{
	size_t count = 0;
	size_t index = 0;

	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		clipboard_remote_stream* stream = &clipboard->remote_streams[index];

		if (!stream->active)
			continue;
		if (generation != 0 && stream->generation != generation)
			continue;
		if (use_stream_id && stream->stream_id != stream_id)
			continue;
		if (require_sent && !stream->sent)
			continue;
		if (count < capacity)
			output[count] = *stream;
		count++;
		memset(stream, 0, sizeof(*stream));
	}
	return count < capacity ? count : capacity;
}

static void fail_local_streams_locked(bridge_clipboard* clipboard, uint64_t generation,
                                      uint32_t stream_id, bool use_stream_id,
                                      uint32_t* failed_ids, size_t failed_capacity,
                                      size_t* failed_count)
{
	size_t index = 0;

	*failed_count = 0;
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		clipboard_local_stream* stream = &clipboard->local_streams[index];

		if (!stream->active)
			continue;
		if (generation != 0 && stream->generation != generation)
			continue;
		if (use_stream_id && stream->stream_id != stream_id)
			continue;
		if (*failed_count < failed_capacity)
			failed_ids[(*failed_count)++] = stream->stream_id;
		clear_local_stream(stream);
	}
}

static UINT send_file_contents_failure(CliprdrClientContext* context, uint32_t stream_id)
{
	CLIPRDR_FILE_CONTENTS_RESPONSE response;

	memset(&response, 0, sizeof(response));
	response.common.msgType = CB_FILECONTENTS_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_FAIL;
	response.streamId = stream_id;
	return context->ClientFileContentsResponse(context, &response);
}

static UINT send_file_contents_success(CliprdrClientContext* context, uint32_t stream_id,
                                       uint64_t file_size)
{
	CLIPRDR_FILE_CONTENTS_RESPONSE response;
	uint64_t little_endian_size = file_size;

	memset(&response, 0, sizeof(response));
	response.common.msgType = CB_FILECONTENTS_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_OK;
	response.streamId = stream_id;
	response.cbRequested = (UINT32)sizeof(little_endian_size);
	response.requestedData = (const BYTE*)&little_endian_size;
	return context->ClientFileContentsResponse(context, &response);
}

static UINT send_file_contents_range(CliprdrClientContext* context, uint32_t stream_id,
                                     const uint8_t* data, size_t length)
{
	CLIPRDR_FILE_CONTENTS_RESPONSE response;

	if (length > UINT32_MAX)
		return ERROR_INVALID_PARAMETER;
	memset(&response, 0, sizeof(response));
	response.common.msgType = CB_FILECONTENTS_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_OK;
	response.streamId = stream_id;
	response.cbRequested = (UINT32)length;
	response.requestedData = data;
	return context->ClientFileContentsResponse(context, &response);
}

static bool build_text_content(const uint8_t* utf8, size_t utf8_length,
                               clipboard_local_content* content)
{
	WCHAR* wide = NULL;
	size_t wide_length = 0;

	memset(content, 0, sizeof(*content));
	if (utf8_length == 0 || utf8_length > REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES ||
	    !utf8_bytes_valid(utf8, utf8_length) ||
	    !utf8_to_wide(utf8, utf8_length, &wide))
		return false;
	wide_length = wide_length_bounded(wide, utf8_length + 1u);
	if (wide_length + 1u > SIZE_MAX / sizeof(WCHAR) ||
	    (wide_length + 1u) * sizeof(WCHAR) > UINT32_MAX)
	{
		free(wide);
		return false;
	}
	content->text_utf16 = (uint8_t*)wide;
	content->text_length = (wide_length + 1u) * sizeof(WCHAR);
	content->valid = true;
	return true;
}

static bool build_files_content(const uint8_t* name, size_t name_length, uint64_t file_size,
                                uint32_t flags, FILEDESCRIPTORW* descriptor,
                                clipboard_local_file* metadata)
{
	WCHAR* source = NULL;
	WCHAR normalized[REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS] = { 0 };
	const bool directory = (flags & REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY) != 0;
	const bool size_known = (flags & REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN) != 0;

	if ((flags & ~(REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY |
	               REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN)) != 0)
		return false;
	if (!directory && !size_known)
		return false;
	if (name_length == 0 || name_length > REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES ||
	    !utf8_to_wide(name, name_length, &source))
		return false;
	if (!normalize_relative_path(source, normalized,
	                             sizeof(normalized) / sizeof(normalized[0])))
	{
		free(source);
		return false;
	}
	free(source);

	if ((!directory && file_size >= REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES) ||
	    (directory && file_size != 0))
		return false;

	memset(descriptor, 0, sizeof(*descriptor));
	descriptor->dwFlags = (DWORD)(FD_ATTRIBUTES | FD_UNICODE);
	if (size_known)
		descriptor->dwFlags |= (DWORD)FD_FILESIZE;
	descriptor->dwFileAttributes = directory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
	descriptor->nFileSizeHigh = (DWORD)(file_size >> 32);
	descriptor->nFileSizeLow = (DWORD)(file_size & UINT32_MAX);
	wmemcpy(descriptor->cFileName, normalized,
	        sizeof(normalized) / sizeof(normalized[0]));

	metadata->size = file_size;
	metadata->directory = directory;
	return true;
}

static bool build_published_files(const remote_rdp_clipboard_publish_file_v1* files,
                                  uint32_t file_count, clipboard_local_content* content)
{
	FILEDESCRIPTORW* descriptors = NULL;
	clipboard_local_file* metadata = NULL;
	BYTE* serialized = NULL;
	UINT32 serialized_length = 0;
	uint32_t index = 0;
	UINT result = ERROR_SUCCESS;

	memset(content, 0, sizeof(*content));
	if (files == NULL || file_count == 0 ||
	    file_count > REMOTE_RDP_CLIPBOARD_MAX_FILE_COUNT)
		return false;

	descriptors = (FILEDESCRIPTORW*)calloc(file_count, sizeof(FILEDESCRIPTORW));
	metadata = (clipboard_local_file*)calloc(file_count, sizeof(clipboard_local_file));
	if (descriptors == NULL || metadata == NULL)
		goto fail;

	for (index = 0; index < file_count; index++)
	{
		if (files[index].size < sizeof(files[index]) || files[index].name == NULL ||
		    files[index].name_length == 0 ||
		    memchr(files[index].name, 0, files[index].name_length) != NULL)
			goto fail;
		if (!build_files_content(files[index].name, files[index].name_length,
		                         files[index].file_size, files[index].flags,
		                         &descriptors[index], &metadata[index]))
			goto fail;
		if (index > 0)
		{
			uint32_t previous = 0;

			for (previous = 0; previous < index; previous++)
			{
				if (_wcsicmp(descriptors[previous].cFileName,
				             descriptors[index].cFileName) == 0)
					goto fail;
			}
		}
	}

	result = cliprdr_serialize_file_list_ex(CB_STREAM_FILECLIP_ENABLED, descriptors, file_count,
	                                        &serialized, &serialized_length);
	if (result != ERROR_SUCCESS || serialized == NULL || serialized_length == 0)
		goto fail;

	content->files = metadata;
	content->file_count = file_count;
	content->file_descriptor = (uint8_t*)serialized;
	content->file_descriptor_length = serialized_length;
	content->valid = true;
	free(descriptors);
	return true;

fail:
	free(descriptors);
	free(metadata);
	free(serialized);
	return false;
}

static UINT send_format_list(bridge_clipboard* clipboard, CliprdrClientContext* context,
                             const clipboard_local_content* content)
{
	CLIPRDR_FORMAT_LIST list;
	CLIPRDR_FORMAT formats[2];

	if (content->text_utf16 != NULL)
	{
		memset(&list, 0, sizeof(list));
		memset(formats, 0, sizeof(formats));
		formats[0].formatId = CF_UNICODETEXT;
		list.common.msgType = CB_FORMAT_LIST;
		list.numFormats = 1;
		list.formats = formats;
		return context->ClientFormatList(context, &list);
	}
	if (content->file_descriptor != NULL)
	{
		memset(&list, 0, sizeof(list));
		memset(formats, 0, sizeof(formats));
		formats[0].formatId = clipboard->file_group_descriptor_format_id;
		formats[0].formatName = g_file_group_descriptor_name;
		formats[1].formatId = clipboard->file_contents_format_id;
		formats[1].formatName = g_file_contents_name;
		list.common.msgType = CB_FORMAT_LIST;
		list.numFormats = 2;
		list.formats = formats;
		return context->ClientFormatList(context, &list);
	}
	memset(&list, 0, sizeof(list));
	list.common.msgType = CB_FORMAT_LIST;
	return context->ClientFormatList(context, &list);
}

static UINT send_capabilities(CliprdrClientContext* context)
{
	CLIPRDR_CAPABILITIES capabilities;
	CLIPRDR_GENERAL_CAPABILITY_SET general;

	memset(&capabilities, 0, sizeof(capabilities));
	memset(&general, 0, sizeof(general));
	general.capabilitySetType = CB_CAPSTYPE_GENERAL;
	general.capabilitySetLength = CB_CAPSTYPE_GENERAL_LEN;
	general.version = CB_CAPS_VERSION_2;
	general.generalFlags =
	    CB_USE_LONG_FORMAT_NAMES | CB_STREAM_FILECLIP_ENABLED | CB_FILECLIP_NO_FILE_PATHS;
	capabilities.common.msgType = CB_CLIP_CAPS;
	capabilities.cCapabilitiesSets = 1;
	capabilities.capabilitySets = (CLIPRDR_CAPABILITY_SET*)&general;
	return context->ClientCapabilities(context, &capabilities);
}

static bool parse_remote_text(const CLIPRDR_FORMAT_DATA_RESPONSE* response, uint64_t generation,
                              bridge_clipboard* clipboard)
{
	const size_t byte_length = response->common.dataLen;
	const WCHAR* wide = (const WCHAR*)response->requestedFormatData;
	size_t wide_length = 0;
	uint8_t* utf8 = NULL;
	size_t utf8_length = 0;
	size_t index = 0;

	if (byte_length == 0)
	{
		emit_text(clipboard, generation, NULL, 0, REMOTE_RDP_STATUS_OK);
		return true;
	}
	if (byte_length < sizeof(WCHAR) || (byte_length % sizeof(WCHAR)) != 0 ||
	    byte_length > (size_t)REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES * sizeof(WCHAR) ||
	    response->requestedFormatData == NULL)
	{
		emit_text(clipboard, generation, NULL, 0,
		          REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE);
		return false;
	}
	wide_length = byte_length / sizeof(WCHAR);
	while (wide_length > 0 && wide[wide_length - 1u] == L'\0')
		wide_length--;
	for (index = 0; index < wide_length; index++)
	{
		if (wide[index] == L'\0')
		{
			emit_text(clipboard, generation, NULL, 0,
			          REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE);
			return false;
		}
	}
	if (wide_length == 0)
	{
		emit_text(clipboard, generation, NULL, 0, REMOTE_RDP_STATUS_OK);
		return true;
	}
	if (wide_length > (size_t)INT_MAX ||
	    !wide_to_utf8(wide, wide_length, &utf8, &utf8_length) ||
	    utf8_length > REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES)
	{
		free(utf8);
		emit_text(clipboard, generation, NULL, 0, REMOTE_RDP_STATUS_OUT_OF_MEMORY);
		return false;
	}
	emit_text(clipboard, generation, utf8, utf8_length, REMOTE_RDP_STATUS_OK);
	free(utf8);
	return true;
}

static bool parse_remote_files(const CLIPRDR_FORMAT_DATA_RESPONSE* response, uint64_t generation,
                               bridge_clipboard* clipboard)
{
	FILEDESCRIPTORW* descriptors = NULL;
	UINT32 count = 0;
	UINT result = ERROR_SUCCESS;
	remote_rdp_clipboard_file_v1* entries = NULL;
	uint8_t** names = NULL;
	uint32_t index = 0;
	int32_t failure = REMOTE_RDP_STATUS_OK;
	clipboard_remote_files parsed;
	clipboard_remote_files snapshot;
	bool current = false;
	bool snapshot_ready = false;

	memset(&parsed, 0, sizeof(parsed));
	memset(&snapshot, 0, sizeof(snapshot));
	result = cliprdr_parse_file_list(response->requestedFormatData, response->common.dataLen,
	                                 &descriptors, &count);
	if (result != ERROR_SUCCESS || descriptors == NULL || count == 0 ||
	    count > REMOTE_RDP_CLIPBOARD_MAX_FILE_COUNT)
	{
		free(descriptors);
		emit_files(clipboard, generation, NULL, 0,
		           REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE);
		return false;
	}

	entries = (remote_rdp_clipboard_file_v1*)calloc(count, sizeof(entries[0]));
	names = (uint8_t**)calloc(count, sizeof(names[0]));
	if (entries == NULL || names == NULL)
	{
		failure = REMOTE_RDP_STATUS_OUT_OF_MEMORY;
		goto fail;
	}

	for (index = 0; index < count; index++)
	{
		FILEDESCRIPTORW* descriptor = &descriptors[index];
		WCHAR normalized[REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS] = { 0 };
		uint8_t* name_utf8 = NULL;
		size_t name_utf8_length = 0;
		const bool directory =
		    (descriptor->dwFlags & FD_ATTRIBUTES) != 0 &&
		    (descriptor->dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
		const bool size_known = (descriptor->dwFlags & FD_FILESIZE) != 0;
		const uint64_t size =
		    ((uint64_t)descriptor->nFileSizeHigh << 32) | descriptor->nFileSizeLow;

		if (!normalize_relative_path(descriptor->cFileName, normalized,
		                             sizeof(normalized) / sizeof(normalized[0])) ||
		    !wide_to_utf8(normalized, wide_length_bounded(
		                         normalized, sizeof(normalized) / sizeof(normalized[0])),
		                  &name_utf8, &name_utf8_length))
		{
			failure = REMOTE_RDP_STATUS_INVALID_ARGUMENT;
			goto fail;
		}
		if ((!directory && size_known &&
		     size >= REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES) ||
		    (directory && size != 0))
		{
			free(name_utf8);
			failure = REMOTE_RDP_STATUS_CLIPBOARD_FILE_TOO_LARGE;
			goto fail;
		}
		entries[index].size = (uint32_t)sizeof(entries[index]);
		entries[index].flags =
		    (directory ? REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY : 0) |
		    (size_known ? REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN : 0);
		entries[index].list_index = index;
		entries[index].file_size = directory ? 0 : size;
		entries[index].name = name_utf8;
		entries[index].name_length = name_utf8_length;
		names[index] = name_utf8;

		if (index > 0)
		{
			uint32_t previous = 0;

			for (previous = 0; previous < index; previous++)
			{
				WCHAR previous_normalized[REMOTE_RDP_CLIPBOARD_MAX_NAME_CHARS] = { 0 };
				WCHAR* previous_wide = NULL;

				if (!utf8_to_wide(names[previous], entries[previous].name_length,
				                  &previous_wide))
				{
					failure = REMOTE_RDP_STATUS_INVALID_ARGUMENT;
					goto fail;
				}
				if (!normalize_relative_path(
				        previous_wide, previous_normalized,
				        sizeof(previous_normalized) / sizeof(previous_normalized[0])))
				{
					free(previous_wide);
					failure = REMOTE_RDP_STATUS_INVALID_ARGUMENT;
					goto fail;
				}
				free(previous_wide);
				if (_wcsicmp(previous_normalized, normalized) == 0)
				{
					failure = REMOTE_RDP_STATUS_INVALID_ARGUMENT;
					goto fail;
				}
			}
		}
	}

	parsed.entries = entries;
	parsed.names = names;
	parsed.count = count;
	entries = NULL;
	names = NULL;

	EnterCriticalSection(&clipboard->lock);
	if (generation == clipboard->remote_generation)
	{
		clear_remote_files(&clipboard->remote_files);
		clipboard->remote_files = parsed;
		memset(&parsed, 0, sizeof(parsed));
		current = true;
		snapshot_ready = clone_remote_files(&clipboard->remote_files, &snapshot);
	}
	LeaveCriticalSection(&clipboard->lock);

	if (!current)
	{
		clear_remote_files(&parsed);
		free(descriptors);
		return true;
	}
	if (snapshot_ready)
	{
		emit_files(clipboard, generation, snapshot.entries, snapshot.count,
		           REMOTE_RDP_STATUS_OK);
		clear_remote_files(&snapshot);
	}
	else
		emit_files(clipboard, generation, NULL, 0, REMOTE_RDP_STATUS_OUT_OF_MEMORY);
	free(descriptors);
	return true;

fail:
	for (index = 0; index < count; index++)
		free(names != NULL ? names[index] : NULL);
	free(names);
	free(entries);
	free(descriptors);
	emit_files(clipboard, generation, NULL, 0, failure);
	return false;
}

static UINT on_server_capabilities(CliprdrClientContext* context,
                                   const CLIPRDR_CAPABILITIES* capabilities)
{
	(void)context;
	(void)capabilities;
	return CHANNEL_RC_OK;
}

static UINT on_monitor_ready(CliprdrClientContext* context,
                             const CLIPRDR_MONITOR_READY* monitor_ready)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	UINT result = CHANNEL_RC_OK;

	(void)monitor_ready;
	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	clipboard->ready = true;
	clipboard->state = REMOTE_RDP_CLIPBOARD_READY;
	clipboard->capabilities_sent = true;
	LeaveCriticalSection(&clipboard->lock);

	emit_state(clipboard, REMOTE_RDP_CLIPBOARD_READY);
	result = send_capabilities(context);
	if (result != CHANNEL_RC_OK)
		return result;
	return send_format_list(clipboard, context, &(clipboard_local_content){ 0 });
}

static void fail_publication_locked(clipboard_publication* publication, uint64_t* revision,
                                    bool* should_emit)
{
	*revision = publication->revision;
	*should_emit = publication->busy;
	publication->busy = false;
	publication->awaiting_response = false;
	clear_local_content(&publication->content);
}

static UINT on_server_format_list(CliprdrClientContext* context,
                                  const CLIPRDR_FORMAT_LIST* format_list)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	clipboard_remote_stream failed[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	clipboard_format_request requests[2];
	size_t failed_count = 0;
	size_t request_count = 0;
	bool has_text = false;
	bool has_file_descriptor = false;
	bool has_file_contents = false;
	bool has_files = false;
	uint64_t generation = 0;
	uint32_t remote_file_group_descriptor_format_id = 0;
	uint32_t remote_file_contents_format_id = 0;
	CLIPRDR_FORMAT_LIST_RESPONSE list_response;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (format_list == NULL)
		return ERROR_INVALID_PARAMETER;

	memset(requests, 0, sizeof(requests));
	for (UINT32 index = 0; index < format_list->numFormats; index++)
	{
		const CLIPRDR_FORMAT* format = &format_list->formats[index];

		if (format->formatId == CF_UNICODETEXT)
			has_text = true;
		else if (format->formatName != NULL)
		{
			if (_stricmp(format->formatName, g_file_group_descriptor_name) == 0)
			{
				has_file_descriptor = true;
				remote_file_group_descriptor_format_id = format->formatId;
			}
			else if (_stricmp(format->formatName, g_file_contents_name) == 0)
			{
				has_file_contents = true;
				remote_file_contents_format_id = format->formatId;
			}
		}
	}
	has_files = has_file_descriptor && has_file_contents &&
	            remote_file_group_descriptor_format_id != 0 &&
	            remote_file_contents_format_id != 0;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	clipboard->remote_generation++;
	if (clipboard->remote_generation == 0)
		clipboard->remote_generation = 1;
	generation = clipboard->remote_generation;
	clipboard->remote_file_group_descriptor_format_id =
	    has_files ? remote_file_group_descriptor_format_id : 0;
	clipboard->remote_file_contents_format_id =
	    has_files ? remote_file_contents_format_id : 0;
	clear_remote_files(&clipboard->remote_files);
	reset_format_requests(clipboard);
	failed_count = take_remote_streams_locked(clipboard, 0, 0, false, false, failed,
	                                          sizeof(failed) / sizeof(failed[0]));
	if (has_text)
	{
		clipboard->format_requests[clipboard->format_request_count].generation = generation;
		clipboard->format_requests[clipboard->format_request_count].kind =
		    CLIPBOARD_FORMAT_TEXT;
		clipboard->format_request_count++;
	}
	if (has_files)
	{
		clipboard->format_requests[clipboard->format_request_count].generation = generation;
		clipboard->format_requests[clipboard->format_request_count].kind =
		    CLIPBOARD_FORMAT_FILES;
		clipboard->format_request_count++;
	}
	request_count = clipboard->format_request_count;
	memcpy(requests, clipboard->format_requests, request_count * sizeof(requests[0]));
	LeaveCriticalSection(&clipboard->lock);

	fail_remote_streams(clipboard, failed, failed_count,
	                    REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION);

	memset(&list_response, 0, sizeof(list_response));
	list_response.common.msgType = CB_FORMAT_LIST_RESPONSE;
	list_response.common.msgFlags = CB_RESPONSE_OK;
	(void)context->ClientFormatListResponse(context, &list_response);

	if (!has_text)
		emit_text(clipboard, generation, NULL, 0,
		          REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE);
	if (!has_files)
		emit_files(clipboard, generation, NULL, 0,
		           REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE);

	for (size_t index = 0; index < request_count; index++)
	{
		CLIPRDR_FORMAT_DATA_REQUEST request;

		memset(&request, 0, sizeof(request));
		request.common.msgType = CB_FORMAT_DATA_REQUEST;
		request.requestedFormatId = requests[index].kind == CLIPBOARD_FORMAT_TEXT
		                                ? CF_UNICODETEXT
		                                : remote_file_group_descriptor_format_id;
		(void)context->ClientFormatDataRequest(context, &request);
	}
	return CHANNEL_RC_OK;
}

static UINT on_server_format_list_response(CliprdrClientContext* context,
                                           const CLIPRDR_FORMAT_LIST_RESPONSE* response)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	clipboard_local_content published;
	uint64_t revision = 0;
	bool emit = false;
	int32_t status = REMOTE_RDP_STATUS_OK;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (response == NULL)
		return ERROR_INVALID_PARAMETER;
	memset(&published, 0, sizeof(published));

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	if (clipboard->publication.busy && clipboard->publication.awaiting_response)
	{
		revision = clipboard->publication.revision;
		emit = true;
		clipboard->publication.busy = false;
		clipboard->publication.awaiting_response = false;
		if ((response->common.msgFlags & CB_RESPONSE_OK) != 0)
		{
			clear_local_content(&clipboard->local_content);
			clipboard->local_content = clipboard->publication.content;
			clipboard->local_content.revision = revision;
			memset(&clipboard->publication.content, 0,
			       sizeof(clipboard->publication.content));
		}
		else
		{
			status = REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED;
			clear_local_content(&clipboard->publication.content);
		}
	}
	LeaveCriticalSection(&clipboard->lock);

	if (emit)
		emit_publication(clipboard, revision, status);
	return CHANNEL_RC_OK;
}

static UINT on_server_format_data_request(CliprdrClientContext* context,
                                          const CLIPRDR_FORMAT_DATA_REQUEST* request)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	CLIPRDR_FORMAT_DATA_RESPONSE response;
	uint8_t* data = NULL;
	size_t length = 0;
	UINT result = CHANNEL_RC_OK;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (request == NULL)
		return ERROR_INVALID_PARAMETER;
	memset(&response, 0, sizeof(response));
	response.common.msgType = CB_FORMAT_DATA_RESPONSE;
	response.common.msgFlags = CB_RESPONSE_FAIL;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	if (clipboard->local_content.valid &&
	    request->requestedFormatId == CF_UNICODETEXT &&
	    clipboard->local_content.text_utf16 != NULL &&
	    clipboard->local_content.text_length <= UINT32_MAX)
	{
		length = clipboard->local_content.text_length;
		data = (uint8_t*)malloc(length);
		if (data != NULL)
			memcpy(data, clipboard->local_content.text_utf16, length);
	}
	else if (clipboard->local_content.valid &&
	         request->requestedFormatId == clipboard->file_group_descriptor_format_id &&
	         clipboard->local_content.file_descriptor != NULL)
	{
		length = clipboard->local_content.file_descriptor_length;
		data = (uint8_t*)malloc(length);
		if (data != NULL)
			memcpy(data, clipboard->local_content.file_descriptor, length);
	}
	LeaveCriticalSection(&clipboard->lock);

	if (data != NULL)
	{
		response.common.msgFlags = CB_RESPONSE_OK;
		response.common.dataLen = (UINT32)length;
		response.requestedFormatData = data;
	}
	result = context->ClientFormatDataResponse(context, &response);
	free(data);
	return result;
}

static UINT on_server_format_data_response(CliprdrClientContext* context,
                                           const CLIPRDR_FORMAT_DATA_RESPONSE* response)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	clipboard_format_request request = { 0 };
	bool has_request = false;
	bool current = false;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (response == NULL)
		return ERROR_INVALID_PARAMETER;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	if (clipboard->format_request_count > 0)
	{
		request = clipboard->format_requests[clipboard->format_request_head];
		clipboard->format_request_head =
		    (clipboard->format_request_head + 1u) % (sizeof(clipboard->format_requests) /
		                                             sizeof(clipboard->format_requests[0]));
		clipboard->format_request_count--;
		has_request = true;
		current = request.generation == clipboard->remote_generation;
	}
	LeaveCriticalSection(&clipboard->lock);

	if (!has_request || !current)
		return CHANNEL_RC_OK;
	if ((response->common.msgFlags & CB_RESPONSE_OK) == 0)
	{
		if (request.kind == CLIPBOARD_FORMAT_TEXT)
			emit_text(clipboard, request.generation, NULL, 0,
			          REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED);
		else
			emit_files(clipboard, request.generation, NULL, 0,
			           REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED);
		return CHANNEL_RC_OK;
	}
	if (request.kind == CLIPBOARD_FORMAT_TEXT)
		(void)parse_remote_text(response, request.generation, clipboard);
	else
		(void)parse_remote_files(response, request.generation, clipboard);
	return CHANNEL_RC_OK;
}

static UINT on_server_file_contents_request(
    CliprdrClientContext* context, const CLIPRDR_FILE_CONTENTS_REQUEST* request)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	remote_rdp_clipboard_file_contents_request_v1 callback_request;
	clipboard_local_stream* target = NULL;
	size_t index = 0;
	bool duplicate = false;
	uint64_t offset = 0;
	uint64_t file_size = 0;
	uint32_t requested_length = 0;
	uint32_t flags = 0;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (request == NULL)
		return ERROR_INVALID_PARAMETER;
	flags = request->dwFlags & (FILECONTENTS_SIZE | FILECONTENTS_RANGE);
	if (flags != FILECONTENTS_SIZE && flags != FILECONTENTS_RANGE)
		return send_file_contents_failure(context, request->streamId);
	if (flags == FILECONTENTS_RANGE &&
	    request->cbRequested > REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES)
		return send_file_contents_failure(context, request->streamId);

	offset = ((uint64_t)request->nPositionHigh << 32) | request->nPositionLow;
	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	if (!clipboard->local_content.valid ||
	    request->listIndex >= clipboard->local_content.file_count)
	{
		LeaveCriticalSection(&clipboard->lock);
		return send_file_contents_failure(context, request->streamId);
	}
	if (clipboard->local_content.files[request->listIndex].directory)
	{
		LeaveCriticalSection(&clipboard->lock);
		return send_file_contents_failure(context, request->streamId);
	}
	file_size = clipboard->local_content.files[request->listIndex].size;
	if (flags == FILECONTENTS_SIZE)
	{
		LeaveCriticalSection(&clipboard->lock);
		return send_file_contents_success(context, request->streamId, file_size);
	}
	if (request->cbRequested == 0 || request->nPositionHigh != 0 ||
	    offset >= file_size)
	{
		LeaveCriticalSection(&clipboard->lock);
		return send_file_contents_failure(context, request->streamId);
	}
	requested_length = request->cbRequested;
	if (requested_length > file_size - offset)
		requested_length = (uint32_t)(file_size - offset);

	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (clipboard->local_streams[index].active &&
		    clipboard->local_streams[index].stream_id == request->streamId)
		{
			duplicate = true;
			break;
		}
		if (!clipboard->local_streams[index].active && target == NULL)
			target = &clipboard->local_streams[index];
	}
	if (duplicate || target == NULL || clipboard->callbacks.local_file_request == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		return send_file_contents_failure(context, request->streamId);
	}

	memset(target, 0, sizeof(*target));
	target->active = true;
	target->generation = clipboard->local_content.revision;
	target->offset = offset;
	target->file_size = file_size;
	target->stream_id = request->streamId;
	target->requested_length = requested_length;

	memset(&callback_request, 0, sizeof(callback_request));
	callback_request.size = (uint32_t)sizeof(callback_request);
	callback_request.flags = REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE;
	callback_request.stream_id = request->streamId;
	callback_request.list_index = request->listIndex;
	callback_request.generation = target->generation;
	callback_request.offset = offset;
	callback_request.length = requested_length;
	LeaveCriticalSection(&clipboard->lock);

	emit_local_file_request(clipboard, &callback_request);
	return CHANNEL_RC_OK;
}

static UINT on_server_file_contents_response(
    CliprdrClientContext* context, const CLIPRDR_FILE_CONTENTS_RESPONSE* response)
{
	bridge_clipboard* clipboard = context != NULL ? (bridge_clipboard*)context->custom : NULL;
	clipboard_remote_stream stream;
	remote_rdp_clipboard_remote_file_chunk_v1 chunk;
	bool found = false;
	size_t index = 0;
	int32_t status = REMOTE_RDP_STATUS_OK;
	uint64_t file_size = 0;
	const uint8_t* data = NULL;
	size_t data_length = 0;

	if (clipboard == NULL)
		return context == NULL ? ERROR_INVALID_PARAMETER : CHANNEL_RC_OK;
	if (response == NULL)
		return ERROR_INVALID_PARAMETER;
	memset(&stream, 0, sizeof(stream));

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard_context_is_current_locked(clipboard, context))
	{
		LeaveCriticalSection(&clipboard->lock);
		return CHANNEL_RC_OK;
	}
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (clipboard->remote_streams[index].active &&
		    clipboard->remote_streams[index].stream_id == response->streamId)
		{
			stream = clipboard->remote_streams[index];
			memset(&clipboard->remote_streams[index], 0,
			       sizeof(clipboard->remote_streams[index]));
			found = true;
			break;
		}
	}
	LeaveCriticalSection(&clipboard->lock);

	if (!found)
		return CHANNEL_RC_OK;
	if ((response->common.msgFlags & CB_RESPONSE_OK) == 0)
		status = REMOTE_RDP_STATUS_CLIPBOARD_REMOTE_REJECTED;
	else if (stream.flags == FILECONTENTS_SIZE)
	{
		if (response->cbRequested != sizeof(uint64_t) || response->requestedData == NULL)
			status = REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE;
		else
		{
			memcpy(&file_size, response->requestedData, sizeof(file_size));
			if (file_size >= REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES)
				status = REMOTE_RDP_STATUS_CLIPBOARD_FILE_TOO_LARGE;
			else
			{
				EnterCriticalSection(&clipboard->lock);
				if (clipboard->remote_generation == stream.generation &&
				    stream.list_index < clipboard->remote_files.count)
				{
					remote_rdp_clipboard_file_v1* entry =
					    &clipboard->remote_files.entries[stream.list_index];

					if ((entry->flags & REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY) == 0)
					{
						entry->file_size = file_size;
						entry->flags |= REMOTE_RDP_CLIPBOARD_FILE_SIZE_KNOWN;
					}
				}
				LeaveCriticalSection(&clipboard->lock);
				data = response->requestedData;
				data_length = response->cbRequested;
			}
		}
	}
	else
	{
		file_size = stream.file_size;
		data = response->requestedData;
		data_length = response->cbRequested;
		if (data_length > stream.length ||
		    data_length > REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES ||
		    (data_length > 0 && data == NULL) ||
		    (stream.file_size != 0 &&
		     stream.offset + data_length > stream.file_size))
			status = REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE;
	}

	memset(&chunk, 0, sizeof(chunk));
	chunk.size = (uint32_t)sizeof(chunk);
	chunk.status = status;
	chunk.generation = stream.generation;
	chunk.stream_id = stream.stream_id;
	chunk.list_index = stream.list_index;
	chunk.offset = stream.offset;
	chunk.file_size = file_size;
	chunk.data = status == REMOTE_RDP_STATUS_OK ? data : NULL;
	chunk.data_length = status == REMOTE_RDP_STATUS_OK ? data_length : 0;
	emit_remote_chunk(clipboard, &chunk);
	return CHANNEL_RC_OK;
}

bridge_clipboard* bridge_clipboard_new(void)
{
	bridge_clipboard* clipboard = (bridge_clipboard*)calloc(1, sizeof(*clipboard));

	if (clipboard == NULL)
		return NULL;
	InitializeCriticalSection(&clipboard->lock);
	clipboard->state = REMOTE_RDP_CLIPBOARD_UNAVAILABLE;
	clipboard->file_group_descriptor_format_id =
	    RegisterClipboardFormatW(L"FileGroupDescriptorW");
	clipboard->file_contents_format_id = RegisterClipboardFormatW(L"FileContents");
	return clipboard;
}

void bridge_clipboard_free(bridge_clipboard* clipboard)
{
	size_t index = 0;

	if (clipboard == NULL)
		return;
	bridge_clipboard_session_finished(clipboard, REMOTE_RDP_STATUS_CANCELLED);
	clear_local_content(&clipboard->publication.content);
	clear_local_content(&clipboard->local_content);
	clear_remote_files(&clipboard->remote_files);
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
		clear_local_stream(&clipboard->local_streams[index]);
	DeleteCriticalSection(&clipboard->lock);
	free(clipboard);
}

int32_t bridge_clipboard_register_callbacks(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_callbacks_v1* callbacks)
{
	if (clipboard == NULL || callbacks == NULL ||
	    callbacks->size < sizeof(*callbacks) || callbacks->reserved != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	if (clipboard->started || clipboard->callbacks_registered)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_STATE;
	}
	clipboard->callbacks = *callbacks;
	clipboard->callbacks.size = (uint32_t)sizeof(clipboard->callbacks);
	clipboard->callbacks_registered = true;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

void bridge_clipboard_session_started(bridge_clipboard* clipboard)
{
	if (clipboard == NULL)
		return;
	EnterCriticalSection(&clipboard->lock);
	clipboard->started = true;
	clipboard->state = REMOTE_RDP_CLIPBOARD_UNAVAILABLE;
	LeaveCriticalSection(&clipboard->lock);
	emit_state(clipboard, REMOTE_RDP_CLIPBOARD_UNAVAILABLE);
}

void bridge_clipboard_session_finished(bridge_clipboard* clipboard, int32_t status)
{
	clipboard_remote_stream failed[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	CliprdrClientContext* channel = NULL;
	uint64_t publication_revision = 0;
	bool publication_failed = false;
	size_t failed_count = 0;
	size_t index = 0;
	uint32_t state = REMOTE_RDP_CLIPBOARD_DISCONNECTED;
	bool was_started = false;

	if (clipboard == NULL)
		return;
	EnterCriticalSection(&clipboard->lock);
	if (clipboard->finished)
	{
		LeaveCriticalSection(&clipboard->lock);
		return;
	}
	clipboard->finished = true;
	was_started = clipboard->started;
	channel = clipboard->channel;
	if (channel != NULL && channel->custom == clipboard)
		channel->custom = NULL;
	clipboard->ready = false;
	clipboard->channel = NULL;
	clipboard->state = state;
	clipboard->remote_file_group_descriptor_format_id = 0;
	clipboard->remote_file_contents_format_id = 0;
	fail_publication_locked(&clipboard->publication, &publication_revision,
	                        &publication_failed);
	clear_local_content(&clipboard->local_content);
	clear_remote_files(&clipboard->remote_files);
	reset_format_requests(clipboard);
	failed_count = take_remote_streams_locked(clipboard, 0, 0, false, false, failed,
	                                          sizeof(failed) / sizeof(failed[0]));
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
		clear_local_stream(&clipboard->local_streams[index]);
	clear_cancellations(clipboard);
	LeaveCriticalSection(&clipboard->lock);

	if (was_started && publication_failed)
		emit_publication(clipboard, publication_revision,
		                 status == REMOTE_RDP_STATUS_CANCELLED
		                     ? REMOTE_RDP_STATUS_CANCELLED
		                     : REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE);
	if (was_started)
	{
		fail_remote_streams(clipboard, failed, failed_count,
		                    status == REMOTE_RDP_STATUS_CANCELLED
		                        ? REMOTE_RDP_STATUS_CANCELLED
		                        : REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE);
		emit_state(clipboard, state);
	}
}

void bridge_clipboard_channel_connected(bridge_clipboard* clipboard,
                                        CliprdrClientContext* context)
{
	CliprdrClientContext* previous = NULL;

	if (clipboard == NULL || context == NULL)
		return;
	EnterCriticalSection(&clipboard->lock);
	if (clipboard->finished)
	{
		LeaveCriticalSection(&clipboard->lock);
		return;
	}
	previous = clipboard->channel;
	clipboard->channel = context;
	clipboard->ready = false;
	clipboard->capabilities_sent = false;
	clipboard->state = REMOTE_RDP_CLIPBOARD_UNAVAILABLE;
	LeaveCriticalSection(&clipboard->lock);

	if (previous != NULL && previous != context && previous->custom == clipboard)
		previous->custom = NULL;
	context->custom = clipboard;
	context->ServerCapabilities = on_server_capabilities;
	context->MonitorReady = on_monitor_ready;
	context->ServerFormatList = on_server_format_list;
	context->ServerFormatListResponse = on_server_format_list_response;
	context->ServerFormatDataRequest = on_server_format_data_request;
	context->ServerFormatDataResponse = on_server_format_data_response;
	context->ServerFileContentsRequest = on_server_file_contents_request;
	context->ServerFileContentsResponse = on_server_file_contents_response;
}

void bridge_clipboard_channel_disconnected(bridge_clipboard* clipboard,
                                           CliprdrClientContext* context)
{
	clipboard_remote_stream failed[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	uint64_t publication_revision = 0;
	bool publication_failed = false;
	size_t failed_count = 0;
	size_t index = 0;

	if (clipboard == NULL)
		return;
	EnterCriticalSection(&clipboard->lock);
	if (context != NULL && context->custom == clipboard)
		context->custom = NULL;
	if (clipboard->finished)
	{
		LeaveCriticalSection(&clipboard->lock);
		return;
	}
	if (context != NULL && clipboard->channel != context)
	{
		LeaveCriticalSection(&clipboard->lock);
		return;
	}
	clipboard->channel = NULL;
	clipboard->ready = false;
	clipboard->state = REMOTE_RDP_CLIPBOARD_DISCONNECTED;
	clipboard->remote_file_group_descriptor_format_id = 0;
	clipboard->remote_file_contents_format_id = 0;
	fail_publication_locked(&clipboard->publication, &publication_revision,
	                        &publication_failed);
	clear_local_content(&clipboard->local_content);
	clear_remote_files(&clipboard->remote_files);
	reset_format_requests(clipboard);
	failed_count = take_remote_streams_locked(clipboard, 0, 0, false, false, failed,
	                                          sizeof(failed) / sizeof(failed[0]));
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
		clear_local_stream(&clipboard->local_streams[index]);
	clear_cancellations(clipboard);
	LeaveCriticalSection(&clipboard->lock);

	if (publication_failed)
		emit_publication(clipboard, publication_revision,
		                 REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE);
	fail_remote_streams(clipboard, failed, failed_count,
	                    REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE);
	emit_state(clipboard, REMOTE_RDP_CLIPBOARD_DISCONNECTED);
}

int32_t bridge_clipboard_get_generation(bridge_clipboard* clipboard, uint64_t* generation)
{
	if (clipboard == NULL || generation == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	EnterCriticalSection(&clipboard->lock);
	*generation = clipboard->remote_generation;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t bridge_clipboard_publish_text(bridge_clipboard* clipboard,
                                      const remote_rdp_utf8_slice_v1* text,
                                      uint64_t* revision)
{
	clipboard_local_content content;

	if (clipboard == NULL || text == NULL || revision == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	*revision = 0;
	if (text->length == 0 || text->length > REMOTE_RDP_CLIPBOARD_MAX_TEXT_BYTES ||
	    text->data == NULL || !utf8_bytes_valid(text->data, text->length))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if (!build_text_content(text->data, text->length, &content))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard->ready || clipboard->channel == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		clear_local_content(&content);
		return REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE;
	}
	if (clipboard->publication.busy)
	{
		LeaveCriticalSection(&clipboard->lock);
		clear_local_content(&content);
		return REMOTE_RDP_STATUS_QUEUE_FULL;
	}
	clipboard->local_revision++;
	if (clipboard->local_revision == 0)
		clipboard->local_revision = 1;
	clipboard->publication.busy = true;
	clipboard->publication.awaiting_response = false;
	clipboard->publication.revision = clipboard->local_revision;
	clipboard->publication.content = content;
	*revision = clipboard->publication.revision;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t bridge_clipboard_publish_files(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_publish_file_v1* files,
    uint32_t file_count, uint64_t* revision)
{
	clipboard_local_content content;

	if (clipboard == NULL || files == NULL || revision == NULL)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	*revision = 0;
	if (!build_published_files(files, file_count, &content))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard->ready || clipboard->channel == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		clear_local_content(&content);
		return REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE;
	}
	if (clipboard->file_group_descriptor_format_id == 0 ||
	    clipboard->file_contents_format_id == 0)
	{
		LeaveCriticalSection(&clipboard->lock);
		clear_local_content(&content);
		return REMOTE_RDP_STATUS_CLIPBOARD_FORMAT_UNAVAILABLE;
	}
	if (clipboard->publication.busy)
	{
		LeaveCriticalSection(&clipboard->lock);
		clear_local_content(&content);
		return REMOTE_RDP_STATUS_QUEUE_FULL;
	}
	clipboard->local_revision++;
	if (clipboard->local_revision == 0)
		clipboard->local_revision = 1;
	clipboard->publication.busy = true;
	clipboard->publication.awaiting_response = false;
	clipboard->publication.revision = clipboard->local_revision;
	clipboard->publication.content = content;
	*revision = clipboard->publication.revision;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

static bool remote_stream_id_in_use_locked(bridge_clipboard* clipboard, uint32_t stream_id)
{
	size_t index = 0;

	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (clipboard->remote_streams[index].active &&
		    clipboard->remote_streams[index].stream_id == stream_id)
			return true;
	}
	return false;
}

int32_t bridge_clipboard_request_remote_file(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_file_contents_request_v1* request)
{
	clipboard_remote_stream* target = NULL;
	size_t index = 0;
	uint32_t flags = 0;
	uint64_t file_size = 0;

	if (clipboard == NULL || request == NULL || request->size < sizeof(*request) ||
	    request->reserved != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	flags = request->flags & (REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE |
	                          REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE);
	if ((flags != REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE &&
	     flags != REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE) ||
	    request->stream_id == CLIPBOARD_INVALID_STREAM_ID)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	if (!clipboard->ready || clipboard->channel == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE;
	}
	if (request->generation != clipboard->remote_generation)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION;
	}
	if (request->list_index >= clipboard->remote_files.count ||
	    (clipboard->remote_files.entries[request->list_index].flags &
	     REMOTE_RDP_CLIPBOARD_FILE_DIRECTORY) != 0)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	file_size = clipboard->remote_files.entries[request->list_index].file_size;
	if (remote_stream_id_in_use_locked(clipboard, request->stream_id))
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	if (flags == REMOTE_RDP_CLIPBOARD_CONTENTS_RANGE &&
	    (request->length == 0 || request->length > REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES ||
	     request->offset > REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES ||
	     request->offset > file_size || request->length > file_size - request->offset))
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		if (!clipboard->remote_streams[index].active)
		{
			target = &clipboard->remote_streams[index];
			break;
		}
	}
	if (target == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_CLIPBOARD_REQUEST_LIMIT;
	}

	memset(target, 0, sizeof(*target));
	target->active = true;
	target->sent = false;
	target->generation = request->generation;
	target->offset = request->offset;
	target->file_size = file_size;
	target->stream_id = request->stream_id;
	target->list_index = request->list_index;
	target->flags = flags == REMOTE_RDP_CLIPBOARD_CONTENTS_SIZE ? FILECONTENTS_SIZE
	                                                            : FILECONTENTS_RANGE;
	target->length = request->length;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t bridge_clipboard_respond_local_file(
    bridge_clipboard* clipboard,
    const remote_rdp_clipboard_local_file_response_v1* response)
{
	clipboard_local_stream* target = NULL;
	uint8_t* data = NULL;
	size_t index = 0;

	if (clipboard == NULL || response == NULL || response->size < sizeof(*response) ||
	    response->reserved != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
	{
		clipboard_local_stream* stream = &clipboard->local_streams[index];

		if (stream->active && stream->stream_id == response->stream_id)
		{
			target = stream;
			break;
		}
	}
	if (target == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	if (target->generation != response->generation)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_STALE_CLIPBOARD_GENERATION;
	}
	if (target->response_ready)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_STATE;
	}

	if (response->status != REMOTE_RDP_STATUS_OK)
	{
		target->response_ready = true;
		target->response_failed = true;
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_OK;
	}
	if (response->file_size != target->file_size ||
	    response->file_size >= REMOTE_RDP_CLIPBOARD_MAX_FILE_BYTES)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	if (response->data == NULL || response->data_length == 0 ||
	    response->data_length > target->requested_length ||
	    response->data_length > REMOTE_RDP_CLIPBOARD_MAX_RANGE_BYTES ||
	    target->offset + response->data_length > target->file_size)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	}
	data = (uint8_t*)malloc(response->data_length);
	if (data == NULL)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_OUT_OF_MEMORY;
	}
	memcpy(data, response->data, response->data_length);
	target->response_data = data;
	target->response_length = response->data_length;
	target->response_ready = true;
	target->response_failed = false;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

int32_t bridge_clipboard_cancel_file_contents(bridge_clipboard* clipboard,
                                              const remote_rdp_clipboard_cancel_v1* request)
{
	clipboard_cancel_command* target = NULL;

	if (clipboard == NULL || request == NULL || request->size < sizeof(*request) ||
	    request->reserved != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if ((request->flags & ~REMOTE_RDP_CLIPBOARD_CANCEL_ALL) != 0)
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;
	if ((request->flags & REMOTE_RDP_CLIPBOARD_CANCEL_ALL) == 0 &&
	    (request->stream_id == 0 || request->generation == 0))
		return REMOTE_RDP_STATUS_INVALID_ARGUMENT;

	EnterCriticalSection(&clipboard->lock);
	if (clipboard->cancel_count >= REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT)
	{
		LeaveCriticalSection(&clipboard->lock);
		return REMOTE_RDP_STATUS_CLIPBOARD_REQUEST_LIMIT;
	}
	target = &clipboard->cancellations[
	    (clipboard->cancel_head + clipboard->cancel_count) %
	    (sizeof(clipboard->cancellations) / sizeof(clipboard->cancellations[0]))];
	target->generation = request->generation;
	target->stream_id = request->stream_id;
	target->cancel_all = (request->flags & REMOTE_RDP_CLIPBOARD_CANCEL_ALL) != 0;
	clipboard->cancel_count++;
	LeaveCriticalSection(&clipboard->lock);
	return REMOTE_RDP_STATUS_OK;
}

static bool process_publication(bridge_clipboard* clipboard)
{
	CliprdrClientContext* context = NULL;
	clipboard_local_content published;
	uint64_t revision = 0;
	bool should_send = false;
	bool failed = false;
	int32_t failure_status = REMOTE_RDP_STATUS_CLIPBOARD_UNAVAILABLE;
	UINT result = CHANNEL_RC_OK;

	memset(&published, 0, sizeof(published));
	EnterCriticalSection(&clipboard->lock);
	if (clipboard->publication.busy && !clipboard->publication.awaiting_response &&
	    clipboard->ready && clipboard->channel != NULL &&
	    clipboard->publication.content.valid)
	{
		revision = clipboard->publication.revision;
		if (clone_local_content(&clipboard->publication.content, &published))
		{
			context = clipboard->channel;
			clipboard->publication.awaiting_response = true;
			should_send = true;
		}
		else
		{
			failed = true;
			failure_status = REMOTE_RDP_STATUS_OUT_OF_MEMORY;
			clipboard->publication.busy = false;
			clipboard->publication.awaiting_response = false;
			clear_local_content(&clipboard->publication.content);
		}
	}
	else if (clipboard->publication.busy && !clipboard->publication.awaiting_response)
	{
		failed = true;
		revision = clipboard->publication.revision;
		clipboard->publication.busy = false;
		clear_local_content(&clipboard->publication.content);
	}
	LeaveCriticalSection(&clipboard->lock);

	if (!should_send)
	{
		if (failed && revision != 0)
			emit_publication(clipboard, revision, failure_status);
		return false;
	}

	result = send_format_list(clipboard, context, &published);
	clear_local_content(&published);
	if (result != CHANNEL_RC_OK)
	{
		EnterCriticalSection(&clipboard->lock);
		if (clipboard->publication.busy && clipboard->publication.awaiting_response &&
		    clipboard->publication.revision == revision)
		{
			clipboard->publication.busy = false;
			clipboard->publication.awaiting_response = false;
			clear_local_content(&clipboard->publication.content);
		}
		else
			revision = 0;
		LeaveCriticalSection(&clipboard->lock);
		if (revision != 0)
			emit_publication(clipboard, revision, REMOTE_RDP_STATUS_FREERDP_FAILED);
	}
	return true;
}

static bool process_remote_requests(bridge_clipboard* clipboard)
{
	clipboard_remote_stream requests[8];
	size_t request_count = 0;
	size_t index = 0;
	CliprdrClientContext* context = NULL;
	bool wrote = false;

	EnterCriticalSection(&clipboard->lock);
	context = clipboard->channel;
	for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT &&
	                request_count < sizeof(requests) / sizeof(requests[0]);
	     index++)
	{
		clipboard_remote_stream* stream = &clipboard->remote_streams[index];

		if (!stream->active || stream->sent)
			continue;
		stream->sent = true;
		requests[request_count++] = *stream;
	}
	LeaveCriticalSection(&clipboard->lock);

	if (context == NULL)
		return false;
	for (index = 0; index < request_count; index++)
	{
		CLIPRDR_FILE_CONTENTS_REQUEST request;
		UINT result = CHANNEL_RC_OK;

		memset(&request, 0, sizeof(request));
		request.common.msgType = CB_FILECONTENTS_REQUEST;
		request.streamId = requests[index].stream_id;
		request.listIndex = requests[index].list_index;
		request.dwFlags = requests[index].flags;
		request.nPositionLow = (UINT32)(requests[index].offset & UINT32_MAX);
		request.nPositionHigh = (UINT32)(requests[index].offset >> 32);
		request.cbRequested =
		    requests[index].flags == FILECONTENTS_SIZE ? 8u : requests[index].length;
		result = context->ClientFileContentsRequest(context, &request);
		wrote = true;
		if (result != CHANNEL_RC_OK)
		{
			remote_rdp_clipboard_remote_file_chunk_v1 chunk;

			EnterCriticalSection(&clipboard->lock);
			for (size_t slot = 0; slot < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; slot++)
			{
				if (clipboard->remote_streams[slot].active &&
				    clipboard->remote_streams[slot].stream_id ==
				        requests[index].stream_id)
				{
					memset(&clipboard->remote_streams[slot], 0,
					       sizeof(clipboard->remote_streams[slot]));
					break;
				}
			}
			LeaveCriticalSection(&clipboard->lock);
			memset(&chunk, 0, sizeof(chunk));
			chunk.size = (uint32_t)sizeof(chunk);
			chunk.status = REMOTE_RDP_STATUS_FREERDP_FAILED;
			chunk.generation = requests[index].generation;
			chunk.stream_id = requests[index].stream_id;
			chunk.list_index = requests[index].list_index;
			chunk.offset = requests[index].offset;
			chunk.file_size = requests[index].file_size;
			emit_remote_chunk(clipboard, &chunk);
		}
	}
	return wrote;
}

static bool process_local_responses(bridge_clipboard* clipboard)
{
	CliprdrClientContext* context = NULL;
	bool wrote = false;

	EnterCriticalSection(&clipboard->lock);
	context = clipboard->channel;
	LeaveCriticalSection(&clipboard->lock);
	if (context == NULL)
		return false;

	for (;;)
	{
		clipboard_local_stream response;
		bool found = false;
		size_t index = 0;
		UINT result = CHANNEL_RC_OK;

		memset(&response, 0, sizeof(response));
		EnterCriticalSection(&clipboard->lock);
		for (index = 0; index < REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT; index++)
		{
			clipboard_local_stream* stream = &clipboard->local_streams[index];

			if (!stream->active || !stream->response_ready)
				continue;
			response = *stream;
			memset(stream, 0, sizeof(*stream));
			found = true;
			break;
		}
		LeaveCriticalSection(&clipboard->lock);
		if (!found)
			break;

		if (response.response_failed)
			result = send_file_contents_failure(context, response.stream_id);
		else
			result = send_file_contents_range(context, response.stream_id,
			                                  response.response_data,
			                                  response.response_length);
		clear_local_stream(&response);
		wrote = true;
		if (result != CHANNEL_RC_OK)
			break;
	}
	return wrote;
}

static bool process_cancellations(bridge_clipboard* clipboard)
{
	clipboard_cancel_command command = { 0 };
	clipboard_remote_stream failed[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	uint32_t local_ids[REMOTE_RDP_CLIPBOARD_MAX_REQUEST_COUNT];
	size_t failed_count = 0;
	size_t local_count = 0;
	bool found = false;
	bool wrote = false;
	CliprdrClientContext* context = NULL;

	EnterCriticalSection(&clipboard->lock);
	if (clipboard->cancel_count > 0)
	{
		command = clipboard->cancellations[clipboard->cancel_head];
		clipboard->cancel_head =
		    (clipboard->cancel_head + 1u) %
		    (sizeof(clipboard->cancellations) / sizeof(clipboard->cancellations[0]));
		clipboard->cancel_count--;
		found = true;
	}
	context = clipboard->channel;
	if (found)
	{
		failed_count = take_remote_streams_locked(
		    clipboard, command.generation, command.stream_id, command.cancel_all == 0,
		    false, failed, sizeof(failed) / sizeof(failed[0]));
		fail_local_streams_locked(clipboard, command.generation, command.stream_id,
		                          command.cancel_all == 0, local_ids,
		                          sizeof(local_ids) / sizeof(local_ids[0]), &local_count);
	}
	LeaveCriticalSection(&clipboard->lock);

	if (!found)
		return false;
	fail_remote_streams(clipboard, failed, failed_count, REMOTE_RDP_STATUS_CANCELLED);
	if (context != NULL)
	{
		for (size_t index = 0; index < local_count; index++)
		{
			(void)send_file_contents_failure(context, local_ids[index]);
			wrote = true;
		}
	}
	return wrote;
}

bool bridge_clipboard_process(bridge_clipboard* clipboard)
{
	bool wrote = false;

	if (clipboard == NULL)
		return false;
	wrote = process_publication(clipboard) || wrote;
	wrote = process_cancellations(clipboard) || wrote;
	wrote = process_local_responses(clipboard) || wrote;
	wrote = process_remote_requests(clipboard) || wrote;
	return wrote;
}
