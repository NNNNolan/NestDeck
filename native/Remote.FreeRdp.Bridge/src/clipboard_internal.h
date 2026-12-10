#pragma once

#include "remote_rdp_bridge.h"

#include <freerdp/client/cliprdr.h>

#include <stdbool.h>
#include <stdint.h>

typedef struct bridge_clipboard bridge_clipboard;

bridge_clipboard* bridge_clipboard_new(void);
void bridge_clipboard_free(bridge_clipboard* clipboard);

int32_t bridge_clipboard_register_callbacks(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_callbacks_v1* callbacks);
void bridge_clipboard_session_started(bridge_clipboard* clipboard);
void bridge_clipboard_session_finished(bridge_clipboard* clipboard, int32_t status);

void bridge_clipboard_channel_connected(bridge_clipboard* clipboard,
                                        CliprdrClientContext* context);
void bridge_clipboard_channel_disconnected(bridge_clipboard* clipboard,
                                           CliprdrClientContext* context);

int32_t bridge_clipboard_get_generation(bridge_clipboard* clipboard, uint64_t* generation);
int32_t bridge_clipboard_publish_text(bridge_clipboard* clipboard,
                                      const remote_rdp_utf8_slice_v1* text,
                                      uint64_t* revision);
int32_t bridge_clipboard_publish_files(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_publish_file_v1* files,
    uint32_t file_count, uint64_t* revision);
int32_t bridge_clipboard_request_remote_file(
    bridge_clipboard* clipboard, const remote_rdp_clipboard_file_contents_request_v1* request);
int32_t bridge_clipboard_respond_local_file(
    bridge_clipboard* clipboard,
    const remote_rdp_clipboard_local_file_response_v1* response);
int32_t bridge_clipboard_cancel_file_contents(bridge_clipboard* clipboard,
                                              const remote_rdp_clipboard_cancel_v1* request);

bool bridge_clipboard_process(bridge_clipboard* clipboard);
