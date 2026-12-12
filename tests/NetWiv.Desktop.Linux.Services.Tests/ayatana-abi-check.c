#include <stddef.h>
#include <libayatana-appindicator/app-indicator.h>

/* Optional maintainer check; no native helper is built or shipped to consumers.
 * Validate the managed ABI formula against the actual compiler/header/library. */
int main(void)
{
    GTypeQuery object_type = {0}, indicator = {0};
    g_type_query(G_TYPE_OBJECT, &object_type);
    g_type_query(app_indicator_get_type(), &indicator);
    if (object_type.class_size != sizeof(GObjectClass) ||
        indicator.class_size != sizeof(AppIndicatorClass) ||
        indicator.instance_size != sizeof(AppIndicator) ||
        sizeof(AppIndicatorClass) != sizeof(GObjectClass) + 16 * sizeof(void *) ||
        offsetof(AppIndicatorClass, fallback) != sizeof(GObjectClass) + 8 * sizeof(void *) ||
        offsetof(AppIndicatorClass, unfallback) != offsetof(AppIndicatorClass, fallback) + sizeof(void *) ||
        sizeof(GValue) != sizeof(GType) + 2 * sizeof(guint64) ||
        offsetof(GValue, data) != sizeof(GType) ||
        sizeof(GTypeQuery) != 2 * sizeof(void *) + 2 * sizeof(guint))
        return 1;
    g_print("PASS: installed Ayatana/GObject public ABI matches StatusNotifier subclass projection\n");
    return 0;
}
