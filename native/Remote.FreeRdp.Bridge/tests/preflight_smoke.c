#include "remote_rdp_bridge.h"

#include <freerdp/version.h>
#include <winpr/version.h>

#include <Windows.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

typedef uint32_t(__cdecl* abi_version_fn)(void);
typedef uint32_t(__cdecl* capabilities_fn)(void);
typedef int32_t(__cdecl* get_version_info_fn)(remote_rdp_version_info_v1* info, uint32_t info_size);
typedef int32_t(__cdecl* session_create_fn)(const remote_rdp_session_config_v1* config,
                                            const remote_rdp_callbacks_v1* callbacks,
                                            remote_rdp_session** session);
typedef int32_t(__cdecl* session_start_fn)(remote_rdp_session* session);
typedef int32_t(__cdecl* session_cancel_fn)(remote_rdp_session* session, uint32_t reason);
typedef int32_t(__cdecl* session_resolve_certificate_fn)(remote_rdp_session* session,
                                                         uint64_t request_id,
                                                         uint32_t decision);
typedef int32_t(__cdecl* session_copy_frame_fn)(remote_rdp_session* session,
                                                const remote_rdp_rect_v1* rect,
                                                uint8_t* destination,
                                                size_t destination_size,
                                                uint32_t destination_stride);
typedef int32_t(__cdecl* session_queue_input_fn)(remote_rdp_session* session,
                                                 const remote_rdp_input_event_v1* event);
typedef int32_t(__cdecl* session_free_fn)(remote_rdp_session* session);

static int fail(const wchar_t* message, DWORD error)
{
	if (error != ERROR_SUCCESS)
		fwprintf(stderr, L"FAIL: %ls (Win32 error %lu)\n", message, error);
	else
		fwprintf(stderr, L"FAIL: %ls\n", message);
	return 1;
}

static int module_is_in_bridge_directory(const wchar_t* module_name, const wchar_t* bridge_directory)
{
	wchar_t module_path[32768];
	const size_t directory_length = wcslen(bridge_directory);
	DWORD length;

	HMODULE module = GetModuleHandleW(module_name);
	if (module == NULL)
		return 0;

	length = GetModuleFileNameW(module, module_path, (DWORD)(sizeof(module_path) / sizeof(module_path[0])));
	if (length == 0 || length >= (sizeof(module_path) / sizeof(module_path[0])))
		return 0;

	return _wcsnicmp(module_path, bridge_directory, directory_length) == 0 &&
	       module_path[directory_length] == L'\\';
}

int wmain(int argc, wchar_t** argv)
{
	HMODULE module = NULL;
	abi_version_fn abi_version = NULL;
	capabilities_fn capabilities = NULL;
	get_version_info_fn get_version_info = NULL;
	session_create_fn session_create = NULL;
	session_start_fn session_start = NULL;
	session_cancel_fn session_cancel = NULL;
	session_resolve_certificate_fn session_resolve_certificate = NULL;
	session_copy_frame_fn session_copy_frame = NULL;
	session_queue_input_fn session_queue_input = NULL;
	session_free_fn session_free = NULL;
	remote_rdp_version_info_v1 info = { 0 };
	remote_rdp_version_info_v1 small_buffer = { 0 };
	uint32_t abi = 0;
	uint32_t caps = 0;
	const uint32_t expected_caps =
	    REMOTE_RDP_CAPABILITY_SESSION | REMOTE_RDP_CAPABILITY_FRAME |
	    REMOTE_RDP_CAPABILITY_INPUT | REMOTE_RDP_CAPABILITY_CERTIFICATE |
	    REMOTE_RDP_CAPABILITY_GATEWAY | REMOTE_RDP_CAPABILITY_CLIPBOARD;
	int32_t status = REMOTE_RDP_STATUS_OK;
	int result = 1;
	wchar_t bridge_directory[32768];
	wchar_t* last_separator = NULL;
	DWORD full_path_length = 0;

	if (argc != 2)
		return fail(L"expected the bridge DLL path", ERROR_SUCCESS);

	full_path_length = GetFullPathNameW(argv[1], (DWORD)(sizeof(bridge_directory) / sizeof(bridge_directory[0])),
	                                    bridge_directory, NULL);
	if (full_path_length == 0 || full_path_length >= (sizeof(bridge_directory) / sizeof(bridge_directory[0])))
		return fail(L"GetFullPathNameW", GetLastError());
	last_separator = wcsrchr(bridge_directory, L'\\');
	if (last_separator == NULL)
		return fail(L"bridge path has no parent directory", ERROR_SUCCESS);
	*last_separator = L'\0';

	module = LoadLibraryExW(argv[1], NULL,
	                        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
	if (module == NULL)
		return fail(L"LoadLibraryExW", GetLastError());

	abi_version = (abi_version_fn)(void*)GetProcAddress(module, "remote_rdp_abi_version");
	capabilities = (capabilities_fn)(void*)GetProcAddress(module, "remote_rdp_capabilities");
	get_version_info = (get_version_info_fn)(void*)GetProcAddress(
	    module, "remote_rdp_get_version_info");
	session_create =
	    (session_create_fn)(void*)GetProcAddress(module, "remote_rdp_session_create");
	session_start = (session_start_fn)(void*)GetProcAddress(module, "remote_rdp_session_start");
	session_cancel =
	    (session_cancel_fn)(void*)GetProcAddress(module, "remote_rdp_session_cancel");
	session_resolve_certificate = (session_resolve_certificate_fn)(void*)GetProcAddress(
	    module, "remote_rdp_session_resolve_certificate");
	session_copy_frame =
	    (session_copy_frame_fn)(void*)GetProcAddress(module, "remote_rdp_session_copy_frame");
	session_queue_input =
	    (session_queue_input_fn)(void*)GetProcAddress(module, "remote_rdp_session_queue_input");
	session_free = (session_free_fn)(void*)GetProcAddress(module, "remote_rdp_session_free");
	if (abi_version == NULL || capabilities == NULL || get_version_info == NULL ||
	    session_create == NULL || session_start == NULL || session_cancel == NULL ||
	    session_resolve_certificate == NULL || session_copy_frame == NULL ||
	    session_queue_input == NULL || session_free == NULL)
	{
		fail(L"required exports are missing", GetLastError());
		goto cleanup;
	}
	if (GetProcAddress(module, "remote_rdp_session_register_clipboard_callbacks") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_get_generation") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_publish_text") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_publish_files") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_request_remote_file") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_respond_local_file") == NULL ||
	    GetProcAddress(module, "remote_rdp_session_clipboard_cancel_file_contents") == NULL)
	{
		fail(L"required clipboard exports are missing", GetLastError());
		goto cleanup;
	}

	abi = abi_version();
	caps = capabilities();
	status = get_version_info(&info, (uint32_t)sizeof(info));
	if (status != REMOTE_RDP_STATUS_OK)
	{
		fail(L"remote_rdp_get_version_info failed", ERROR_SUCCESS);
		goto cleanup;
	}

	if (abi != REMOTE_RDP_ABI_VERSION || info.abi_version != REMOTE_RDP_ABI_VERSION)
	{
		fail(L"ABI version mismatch", ERROR_SUCCESS);
		goto cleanup;
	}
	if (caps != expected_caps || info.capabilities != expected_caps)
	{
		fail(L"capability set does not match the implemented ABI", ERROR_SUCCESS);
		goto cleanup;
	}
	if (info.size != sizeof(info))
	{
		fail(L"version info size mismatch", ERROR_SUCCESS);
		goto cleanup;
	}
	if (info.freerdp_major != FREERDP_VERSION_MAJOR ||
	    info.freerdp_minor != FREERDP_VERSION_MINOR ||
	    info.freerdp_revision != FREERDP_VERSION_REVISION)
	{
		fail(L"linked FreeRDP version mismatch", ERROR_SUCCESS);
		goto cleanup;
	}
	if (info.winpr_major != WINPR_VERSION_MAJOR || info.winpr_minor != WINPR_VERSION_MINOR ||
	    info.winpr_revision != WINPR_VERSION_REVISION)
	{
		fail(L"linked WinPR version mismatch", ERROR_SUCCESS);
		goto cleanup;
	}
	if (strcmp(info.freerdp_version, FREERDP_VERSION_FULL) != 0 ||
	    strcmp(info.winpr_version, WINPR_VERSION_FULL) != 0)
	{
		fail(L"linked version string mismatch", ERROR_SUCCESS);
		goto cleanup;
	}
	if (get_version_info(&small_buffer, 0) != REMOTE_RDP_STATUS_BUFFER_TOO_SMALL)
	{
		fail(L"small-buffer status is incorrect", ERROR_SUCCESS);
		goto cleanup;
	}
	if (!module_is_in_bridge_directory(L"freerdp3.dll", bridge_directory) ||
	    !module_is_in_bridge_directory(L"freerdp-client3.dll", bridge_directory) ||
	    !module_is_in_bridge_directory(L"winpr3.dll", bridge_directory) ||
	    !module_is_in_bridge_directory(L"libssl-3-x64.dll", bridge_directory) ||
	    !module_is_in_bridge_directory(L"libcrypto-3-x64.dll", bridge_directory))
	{
		fail(L"runtime dependency was not loaded from the bridge directory", ERROR_SUCCESS);
		goto cleanup;
	}

	wprintf(L"bridge=%ls\n", argv[1]);
	wprintf(L"dependency_directory=%ls\n", bridge_directory);
	wprintf(L"abi=%lu\n", (unsigned long)abi);
	wprintf(L"capabilities=%lu\n", (unsigned long)caps);
	wprintf(L"freerdp=%hs %lu.%lu.%lu\n", info.freerdp_version,
	        (unsigned long)info.freerdp_major, (unsigned long)info.freerdp_minor,
	        (unsigned long)info.freerdp_revision);
	wprintf(L"winpr=%hs %lu.%lu.%lu\n", info.winpr_version,
	        (unsigned long)info.winpr_major, (unsigned long)info.winpr_minor,
	        (unsigned long)info.winpr_revision);
	wprintf(L"result=pass\n");

	result = 0;

cleanup:
	if (module != NULL)
		FreeLibrary(module);
	return result;
}
