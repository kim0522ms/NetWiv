#ifndef NETWIV_APPLE_H
#define NETWIV_APPLE_H
#include <stddef.h>
#include <stdint.h>

#ifdef NW_WHITE_LABEL
#define NW_SCHEME "appweb"
#define NW_SCRIPT_PREFIX "__APPWEB_"
#else
#define NW_SCHEME "netwiv"
#define NW_SCRIPT_PREFIX "__NETWIV_"
#endif

/* This ABI forwards AppKit/WebKit objects only. Policy and task registries live in .NET. */
typedef void (*nw_wake_callback)(void *context);
typedef void (*nw_application_callback)(void *context, int event, size_t count, const char *const *urls);
/* Application event 4 reports rejected activation input without partial delivery. */
enum { NW_ACTIVATION_MAX_URLS = 128, NW_ACTIVATION_MAX_UTF8_BYTES = 1024 * 1024 };
typedef void (*nw_window_callback)(void *context, int event, const char *value,
                                   const char *source, int main_frame, void *task);
enum { NW_COMMIT = 1, NW_MESSAGE = 2, NW_CLOSED = 3,
       NW_SCHEME_START = 4, NW_SCHEME_STOP = 5, NW_CRASH = 6, NW_BOOLEAN_RESULT = 7,
       NW_CLOSE_REQUEST = 8, NW_WINDOW_CHANGED = 9, NW_WINDOW_STATE_FAILED = 10, NW_DATA_CLEARED = 11,
       NW_BINARY_RESULT = 12, NW_NAVIGATION_FAILED = 13, NW_EXTERNAL_DROP = 14 };
typedef struct {
    double x, y, outer_width, outer_height, client_width, client_height, scale;
    int state, visible, focused, decorated, resizable, topmost, enabled, focusable;
} nw_apple_window_snapshot;
typedef struct { double zoom; int loading, can_go_back, can_go_forward; } nw_apple_webview_snapshot;
typedef struct { uint32_t identifier; int primary; double x, y, width, height, work_x, work_y, work_width, work_height, scale; } nw_apple_monitor;
uint32_t nw_apple_abi_version(void);
int nw_apple_is_main_thread(void);
void *nw_apple_application_create(nw_wake_callback callback, nw_application_callback events, void *context);
int nw_apple_application_run(void *application);
void nw_apple_application_wake(void *application);
void nw_apple_application_stop(void *application);
void nw_apple_application_release(void *application);
void *nw_apple_window_create(const char *title, int width, int height, int visible,
                            const char *script, void *browser_context, nw_window_callback callback, void *context);
void *nw_apple_window_handle(void *window);
int nw_apple_window_title(void *window, const char *title);
int nw_apple_window_bounds(void *window, int width, int height);
int nw_apple_window_show(void *window);
int nw_apple_window_activate_application(void *window);
int nw_apple_window_focus(void *window);
int nw_apple_webview_focus(void *window);
int nw_apple_webview_policies(void *window, int javascript, int zoom_keys, int inspectable);
int nw_apple_webview_drop_mode(void *window, int mode);
int nw_apple_window_focusable(void *window, int focusable);
/* Menu action accepts an exact native NSWindow, not the managed window-owner handle. */
int nw_apple_window_menu_fullscreen(void *native_window);
int nw_apple_window_navigate(void *window, const char *uri);
/* UI-thread-only navigation admission/start identity; event 13 carries its
   captured generation in task, not an Objective-C object pointer. */
uint64_t nw_apple_window_navigation_generation(void *window);
int nw_apple_window_evaluate(void *window, const char *script);
int nw_apple_window_evaluate_boolean(void *window, const char *script, uint64_t request);
/* Binary offers synchronously copy the borrow. Result 1 admits, -1 revokes,
   0 fails. Event 12: status 0 received, 1 cancelled, 2 native failure. */
int nw_apple_binary_activate(void *window, const char *nonce, const char *epoch, const char *capability, const char *challenge, const char *source);
int nw_apple_binary_offer(void *window, uint64_t operation, const char *nonce, const char *epoch,
    const uint8_t *request, size_t request_length, int64_t sequence, const uint8_t *bytes, size_t length);
void nw_apple_binary_cancel(void *window, uint64_t operation);
void nw_apple_binary_clear(void *window);
int nw_apple_window_release(void *window);
int nw_apple_window_snapshot_get(void *window, nw_apple_window_snapshot *snapshot);
int nw_apple_window_position(void *window, int x, int y);
int nw_apple_window_client_size(void *window, double width, double height);
int nw_apple_window_constraints(void *window, double min_width, double min_height, double max_width, double max_height);
int nw_apple_window_state(void *window, int state);
int nw_apple_window_visible(void *window, int visible);
int nw_apple_window_decorated(void *window, int decorated);
int nw_apple_window_resizable(void *window, int resizable);
int nw_apple_window_topmost(void *window, int topmost);
int nw_apple_window_enabled(void *window, int enabled);
int nw_apple_window_center(void *window);
int nw_apple_window_effect(void *window, int effect);
int nw_apple_webview_snapshot_get(void *window, nw_apple_webview_snapshot *snapshot);
int nw_apple_webview_history(void *window, int operation);
int nw_apple_webview_zoom(void *window, double factor);
int nw_apple_webview_clear_data(void *window, int kinds, uint64_t operation);
int nw_apple_application_visible(int visible);
int nw_apple_monitor_count(void);
int nw_apple_monitor_get(int index, nw_apple_monitor *monitor);
uint32_t nw_apple_window_monitor(void *window);
int nw_apple_context_proxy(void *context, const char *host, const char *port, int kind);
void *nw_apple_context_create(int ephemeral, const char *identifier);
char *nw_apple_bundle_identifier(void);
void *nw_apple_child_create(void *parent, double x, double y, double width, double height,
                           const char *script, void *context, nw_window_callback callback, void *callback_context);
int nw_apple_child_bounds(void *child, double x, double y, double width, double height);
int nw_apple_child_visible(void *child, int visible);
int nw_apple_child_reparent(void *child, void *parent, double x, double y, double width, double height);
int nw_apple_window_cursor(void *window, int icon);
int nw_apple_window_cursor_visible(void *window, int visible);
int nw_apple_window_cursor_position(void *window, int x, int y);
int nw_apple_window_cursor_lock(void *window, int locked);
int nw_apple_window_hit_test(void *window, int visible);
int nw_apple_window_move_drag(void *window);
int nw_apple_window_attention(void *window, int critical, int requested);
int nw_apple_window_badge(void *window, const char *text);
int nw_apple_window_workspaces(void *window, int all);
int nw_apple_window_titlebar(void *window, int style);
int nw_apple_window_owner(void *window, void *parent);
int nw_apple_webview_user_agent(void *window, const char *agent);
int nw_apple_webview_background(void *window, uint8_t red, uint8_t green, uint8_t blue, uint8_t alpha);
int nw_apple_webview_print(void *window);
void nw_apple_object_retain(void *object);
void nw_apple_object_release(void *object);
/* Borrowed request values remain valid while the caller retains the task. */
const char *nw_apple_task_method(void *task);
/* Header text is malloc-owned; release with nw_apple_string_free. */
char *nw_apple_task_headers(void *task);
void nw_apple_string_free(char *value);
const uint8_t *nw_apple_task_body(void *task, size_t *length, int *has_stream);
/* Return a retained, unopened stream. Read off the UI thread and close exactly once. */
void *nw_apple_task_body_stream(void *task);
intptr_t nw_apple_body_read(void *body, uint8_t *buffer, size_t count);
void nw_apple_body_close(void *body);
int nw_apple_task_response(void *task, int status, const char *content_type,
                           const char *headers);
int nw_apple_task_data(void *task, const uint8_t *bytes, size_t length);
int nw_apple_task_finish(void *task);
int nw_apple_task_fail(void *task);

/* Typed AppKit services. The sink owns no command or resource registry. */
typedef void (*nw_apple_action_callback)(void *context, int64_t identifier, int detail);
typedef void (*nw_apple_completion_callback)(void *context, uint64_t operation, int64_t status);
typedef void (*nw_apple_files_callback)(void *context, uint64_t operation, int status,
                                      size_t count, const char *const *paths);
/* About phase 1 must retain the exact snapshot before presentation; phase 0
   releases it after native close. Return zero from phase 1 to refuse admission. */
typedef int (*nw_apple_about_callback)(void *context, void *item, int64_t identifier, uint64_t operation, int phase);
typedef struct {
    int kind, button, state, has_rectangle;
    double x, y, rectangle_x, rectangle_y, rectangle_width, rectangle_height;
} nw_apple_status_pointer;
/* The event pointer is borrowed only for this callback. Coordinates are physical
   AppKit desktop coordinates, with the same bottom-left axes as monitor APIs. */
typedef void (*nw_apple_status_pointer_callback)(void *context, int64_t identifier,
                                               const nw_apple_status_pointer *event);
void *nw_apple_services_create(nw_apple_action_callback action, nw_apple_completion_callback completion,
                              nw_apple_files_callback files, void *context);
void nw_apple_services_release(void *services);
int nw_apple_services_dock_progress(void *services, int state, double value);
int nw_apple_services_about_set(void *services, nw_apple_about_callback callback);
int nw_apple_services_about_cancel(void *services, uint64_t operation);
void nw_apple_services_wake(void *services);
int nw_apple_services_cancel_status_menus(void *services);
void *nw_apple_menu_create(const char *title);
void *nw_apple_menu_item_create(void *services, int64_t identifier, const char *title,
                               int enabled, int checked, int separator,
                               const char *key, uint64_t modifiers, int role);
int nw_apple_menu_append(void *menu, void *item, void *submenu);
int nw_apple_menu_item_image(void *item, const uint8_t *rgba, int width, int height);
int nw_apple_menu_item_about(void *item, const char *name, const char *version, const char *short_version,
                            const char *credits, const char *website, const char *website_label,
                            const uint8_t *rgba, int width, int height);
void nw_apple_menu_item_release(void *item);
void nw_apple_menu_release(void *menu);
void *nw_apple_menu_attach(void *services, void *window, void *menu);
int nw_apple_menu_activate(void *attachment);
int nw_apple_menu_popup(void *menu, void *window, int has_position, int x, int y);
/* Consumes the attachment even when graph detachment reports failure. */
int nw_apple_menu_detach(void *attachment);
void *nw_apple_status_create(void *services, int64_t identifier, const char *title, const char *tooltip,
                            const uint8_t *rgba, int width, int height);
int nw_apple_status_update(void *status, const char *title, const char *tooltip, void *menu, int visible);
int nw_apple_status_popup(void *status, void *menu);
int nw_apple_status_image(void *status, const uint8_t *rgba, int width, int height);
int nw_apple_status_rectangle(void *status, double *x, double *y, double *width, double *height);
int nw_apple_status_pointer_set(void *status, nw_apple_status_pointer_callback callback, void *context);
int nw_apple_status_release(void *status);
void *nw_apple_hotkey_register(void *services, int64_t identifier, uint32_t key, uint32_t modifiers, int *error);
int nw_apple_hotkey_release(void *hotkey);
int nw_apple_keycode_for_character(const char *character, uint32_t *keycode);
uint8_t *nw_apple_pasteboard_read(int format, size_t *length, int *present);
int nw_apple_pasteboard_clear(void);
int nw_apple_pasteboard_write(int format, const uint8_t *bytes, size_t length);
int nw_apple_pasteboard_write_image(const uint8_t *rgba, int width, int height);
uint8_t *nw_apple_pasteboard_read_image(int *width, int *height, size_t *length, int *present);
uint8_t *nw_apple_image_decode(const uint8_t *bytes, size_t length, int *width, int *height, size_t *output_length);
void *nw_apple_file_dialog(void *services, uint64_t operation, void *parent, int kind,
                          const char *title, const char *directory, const char *filename, const char *extensions);
void *nw_apple_message_dialog(void *services, uint64_t operation, void *parent, const char *title,
                             const char *message, int buttons, int icon, const char *ok_label,
                             const char *cancel_label, const char *yes_label, const char *no_label);
void nw_apple_dialog_cancel(void *dialog);
void nw_apple_dialog_release(void *dialog);
int nw_apple_notification_permission(void *services, uint64_t operation);
/* Submit: 1 admitted, 0 invalid/error, -1 invalid named bundle sound,
   -2 notification delegate ownership conflict. Completion reports OS submission. */
int nw_apple_notification_submit(void *services, uint64_t operation, const char *application_id,
                                 const char *identifier, const char *title, const char *body,
                                 int sound_mode, const char *sound_name, int foreground_mode);
char *nw_apple_directory(int kind);
#endif
