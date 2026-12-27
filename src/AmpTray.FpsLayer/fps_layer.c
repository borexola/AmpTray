/* AmpTray's Linux Vulkan presentation counter. No rendering, GPU work or frame limiting.
 * The loader discovers this layer through a per-user implicit-layer manifest.
 * Only vkNegotiateLoaderLayerInterfaceVersion is exported; all other calls use the
 * loader's dispatch chain, including applications using vkGetDeviceProcAddr directly.
 */
#define _GNU_SOURCE
#define VK_NO_PROTOTYPES
#include <vulkan/vk_layer.h>
#include <pthread.h>
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <time.h>
#include <unistd.h>

typedef struct Instance {
    void *key;
    VkInstance handle;
    PFN_vkGetInstanceProcAddr gipa;
    PFN_GetPhysicalDeviceProcAddr gpdpa;
    PFN_vkDestroyInstance destroy;
    struct Instance *next;
} Instance;

typedef struct Counter {
    VkSwapchainKHR chain;
    uint64_t since, frames, touched;
} Counter;

typedef struct Device {
    void *key;
    PFN_vkGetDeviceProcAddr gdpa;
    PFN_vkDestroyDevice destroy;
    PFN_vkQueuePresentKHR present;
    PFN_vkDestroySwapchainKHR destroy_chain;
    Counter counters[32]; /* bounded; a new swapchain replaces the least recently used */
    struct Device *next;
} Device;

static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
static Instance *instances;
static Device *devices;
static int channel = -1;
static struct sockaddr_un destination;
static socklen_t destination_length;

static void *key(void *handle) { return *(void **)handle; }
static Instance *find_instance(void *handle) {
    void *k = key(handle);
    for (Instance *i = instances; i; i = i->next) if (i->key == k) return i;
    return NULL;
}
static Device *find_device(void *handle) {
    void *k = key(handle);
    for (Device *d = devices; d; d = d->next) if (d->key == k) return d;
    return NULL;
}
static void *allocate(const VkAllocationCallbacks *a, size_t size) {
    void *p = a ? a->pfnAllocation(a->pUserData, size, _Alignof(max_align_t),
                                  VK_SYSTEM_ALLOCATION_SCOPE_OBJECT) : malloc(size);
    if (p) memset(p, 0, size);
    return p;
}
static void release(const VkAllocationCallbacks *a, void *p) {
    if (a) a->pfnFree(a->pUserData, p); else free(p);
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL get_instance(VkInstance, const char *);
static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL get_device(VkDevice, const char *);

static VKAPI_ATTR VkResult VKAPI_CALL create_instance(const VkInstanceCreateInfo *info,
        const VkAllocationCallbacks *a, VkInstance *out) {
    VkLayerInstanceCreateInfo *link = (VkLayerInstanceCreateInfo *)info->pNext;
    while (link && (link->sType != VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO ||
                    link->function != VK_LAYER_LINK_INFO))
        link = (VkLayerInstanceCreateInfo *)link->pNext;
    if (!link || !link->u.pLayerInfo) return VK_ERROR_INITIALIZATION_FAILED;
    Instance *i = allocate(a, sizeof(*i));
    if (!i) return VK_ERROR_OUT_OF_HOST_MEMORY;
    i->gipa = link->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    i->gpdpa = link->u.pLayerInfo->pfnNextGetPhysicalDeviceProcAddr;
    PFN_vkCreateInstance next = (PFN_vkCreateInstance)i->gipa(VK_NULL_HANDLE, "vkCreateInstance");
    link->u.pLayerInfo = link->u.pLayerInfo->pNext;
    VkResult r = next(info, a, out);
    if (r != VK_SUCCESS) { release(a, i); return r; }
    i->key = key(*out);
    i->handle = *out;
    i->destroy = (PFN_vkDestroyInstance)i->gipa(*out, "vkDestroyInstance");
    pthread_mutex_lock(&gate);
    i->next = instances;
    instances = i;
    pthread_mutex_unlock(&gate);
    return r;
}

static VKAPI_ATTR void VKAPI_CALL destroy_instance(VkInstance instance, const VkAllocationCallbacks *a) {
    if (!instance) return;
    pthread_mutex_lock(&gate);
    Instance *i = find_instance(instance);
    if (i) {
        Instance **at = &instances;
        while (*at != i) at = &(*at)->next;
        *at = i->next;
    }
    pthread_mutex_unlock(&gate);
    if (i) { i->destroy(instance, a); release(a, i); }
}

static VKAPI_ATTR VkResult VKAPI_CALL create_device(VkPhysicalDevice physical,
        const VkDeviceCreateInfo *info, const VkAllocationCallbacks *a, VkDevice *out) {
    VkLayerDeviceCreateInfo *link = (VkLayerDeviceCreateInfo *)info->pNext;
    while (link && (link->sType != VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO ||
                    link->function != VK_LAYER_LINK_INFO))
        link = (VkLayerDeviceCreateInfo *)link->pNext;
    if (!link || !link->u.pLayerInfo) return VK_ERROR_INITIALIZATION_FAILED;
    Device *d = allocate(a, sizeof(*d));
    if (!d) return VK_ERROR_OUT_OF_HOST_MEMORY;
    PFN_vkGetInstanceProcAddr gipa = link->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    d->gdpa = link->u.pLayerInfo->pfnNextGetDeviceProcAddr;
    pthread_mutex_lock(&gate);
    Instance *i = find_instance(physical);
    VkInstance instance = i ? i->handle : VK_NULL_HANDLE;
    pthread_mutex_unlock(&gate);
    PFN_vkCreateDevice next = (PFN_vkCreateDevice)gipa(instance, "vkCreateDevice");
    if (!next) { release(a, d); return VK_ERROR_INITIALIZATION_FAILED; }
    link->u.pLayerInfo = link->u.pLayerInfo->pNext;
    VkResult r = next(physical, info, a, out);
    if (r != VK_SUCCESS) { release(a, d); return r; }
    d->key = key(*out);
    d->destroy = (PFN_vkDestroyDevice)d->gdpa(*out, "vkDestroyDevice");
    d->present = (PFN_vkQueuePresentKHR)d->gdpa(*out, "vkQueuePresentKHR");
    d->destroy_chain = (PFN_vkDestroySwapchainKHR)d->gdpa(*out, "vkDestroySwapchainKHR");
    pthread_mutex_lock(&gate);
    d->next = devices;
    devices = d;
    pthread_mutex_unlock(&gate);
    return r;
}

static VKAPI_ATTR void VKAPI_CALL destroy_device(VkDevice device, const VkAllocationCallbacks *a) {
    if (!device) return;
    pthread_mutex_lock(&gate);
    Device *d = find_device(device);
    if (d) {
        Device **at = &devices;
        while (*at != d) at = &(*at)->next;
        *at = d->next;
    }
    pthread_mutex_unlock(&gate);
    if (d) { d->destroy(device, a); release(a, d); }
}

/* Called under gate. Datagram sends never wait for the reader; a missing/slow widget
 * loses samples rather than stalling a game. No disk writes or background threads. */
static void publish(Device *d, Counter *c, uint64_t elapsed) {
    if (channel < 0) {
        const char *runtime = getenv("XDG_RUNTIME_DIR");
        if (!runtime || runtime[0] != '/') return;
        /* Abstract sockets cross Steam's filesystem sandbox without exposing a host file.
         * The exact name length matters: trailing NUL bytes are part of an abstract name. */
        size_t length = strlen(runtime);
        while (length > 1 && runtime[length - 1] == '/') length--;
        int n = snprintf(destination.sun_path + 1, sizeof(destination.sun_path) - 1,
                         "%.*s%samptray-fps.sock", (int)length, runtime,
                         runtime[length - 1] == '/' ? "" : "/");
        if (n < 0 || (size_t)n >= sizeof(destination.sun_path) - 1) return;
        destination_length = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + 1 + n);
        destination.sun_family = AF_UNIX;
        channel = socket(AF_UNIX, SOCK_DGRAM | SOCK_NONBLOCK | SOCK_CLOEXEC, 0);
        if (channel < 0) return;
    }
    char message[192];
    int n = snprintf(message, sizeof(message), "ATFPS1 %ld %llu %llu %llu %llu",
                     (long)getpid(), (unsigned long long)(uintptr_t)d,
                     (unsigned long long)(uintptr_t)c->chain,
                     (unsigned long long)c->frames, (unsigned long long)elapsed);
    if (n > 0 && (size_t)n < sizeof(message))
        (void)sendto(channel, message, (size_t)n, MSG_DONTWAIT | MSG_NOSIGNAL,
                     (struct sockaddr *)&destination, destination_length);
}

static VKAPI_ATTR VkResult VKAPI_CALL present(VkQueue queue, const VkPresentInfoKHR *info) {
    pthread_mutex_lock(&gate);
    Device *d = find_device(queue);
    PFN_vkQueuePresentKHR next = d ? d->present : NULL;
    pthread_mutex_unlock(&gate);
    if (!next) return VK_ERROR_INITIALIZATION_FAILED;
    VkResult r = next(queue, info);
    struct timespec time;
    if (clock_gettime(CLOCK_MONOTONIC, &time) != 0) return r;
    uint64_t now = (uint64_t)time.tv_sec * 1000000000u + (uint64_t)time.tv_nsec;
    pthread_mutex_lock(&gate);
    for (uint32_t j = 0; j < info->swapchainCount; j++) {
        VkResult result = info->pResults ? info->pResults[j] : r;
        if (result != VK_SUCCESS && result != VK_SUBOPTIMAL_KHR) continue;
        Counter *c = NULL, *oldest = &d->counters[0];
        for (size_t k = 0; k < 32; k++) {
            Counter *candidate = &d->counters[k];
            if (candidate->chain == info->pSwapchains[j]) { c = candidate; break; }
            if (candidate->touched < oldest->touched) oldest = candidate;
        }
        if (!c) {
            c = oldest;
            memset(c, 0, sizeof(*c));
            c->chain = info->pSwapchains[j];
        }
        /* Starting or resuming: the first present is a time origin, not an interval. */
        if (!c->since || now - c->touched > 2000000000u) {
            c->since = now;
            c->frames = 0;
        } else {
            c->frames++;
        }
        c->touched = now;
        if (now - c->since >= 500000000u) {
            publish(d, c, now - c->since);
            c->since = now;
            c->frames = 0;
        }
    }
    pthread_mutex_unlock(&gate);
    return r;
}

static VKAPI_ATTR void VKAPI_CALL destroy_chain(VkDevice device, VkSwapchainKHR chain,
        const VkAllocationCallbacks *a) {
    pthread_mutex_lock(&gate);
    Device *d = find_device(device);
    PFN_vkDestroySwapchainKHR next = d ? d->destroy_chain : NULL;
    if (d) for (size_t k = 0; k < 32; k++)
        if (d->counters[k].chain == chain) memset(&d->counters[k], 0, sizeof(Counter));
    pthread_mutex_unlock(&gate);
    if (next) next(device, chain, a);
}

static PFN_vkVoidFunction intercept(const char *name) {
#define ENTRY(n, f) if (!strcmp(name, n)) return (PFN_vkVoidFunction)f
    ENTRY("vkGetInstanceProcAddr", get_instance);
    ENTRY("vkGetDeviceProcAddr", get_device);
    ENTRY("vkCreateInstance", create_instance);
    ENTRY("vkDestroyInstance", destroy_instance);
    ENTRY("vkCreateDevice", create_device);
    ENTRY("vkDestroyDevice", destroy_device);
    ENTRY("vkQueuePresentKHR", present);
    ENTRY("vkDestroySwapchainKHR", destroy_chain);
#undef ENTRY
    return NULL;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL get_instance(VkInstance instance, const char *name) {
    if (!name) return NULL;
    /* During chain construction the loader can pass its not-yet-created instance. */
    if (!strcmp(name, "vkCreateInstance")) return (PFN_vkVoidFunction)create_instance;
    if (!strcmp(name, "vkGetInstanceProcAddr")) return (PFN_vkVoidFunction)get_instance;
    if (!instance) return NULL;
    pthread_mutex_lock(&gate);
    Instance *i = find_instance(instance);
    PFN_vkGetInstanceProcAddr next = i ? i->gipa : NULL;
    pthread_mutex_unlock(&gate);
    PFN_vkVoidFunction downstream = next ? next(instance, name) : NULL;
    PFN_vkVoidFunction own = intercept(name);
    return downstream && own ? own : downstream;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL get_device(VkDevice device, const char *name) {
    if (!device || !name) return NULL;
    pthread_mutex_lock(&gate);
    Device *d = find_device(device);
    PFN_vkGetDeviceProcAddr next = d ? d->gdpa : NULL;
    pthread_mutex_unlock(&gate);
    PFN_vkVoidFunction downstream = next ? next(device, name) : NULL;
    PFN_vkVoidFunction own = intercept(name);
    return downstream && own ? own : downstream;
}

static VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL get_physical(VkInstance instance, const char *name) {
    if (!instance || !name) return NULL;
    pthread_mutex_lock(&gate);
    Instance *i = find_instance(instance);
    PFN_GetPhysicalDeviceProcAddr next = i ? i->gpdpa : NULL;
    pthread_mutex_unlock(&gate);
    return next ? next(instance, name) : NULL;
}

__attribute__((visibility("default")))
VKAPI_ATTR VkResult VKAPI_CALL vkNegotiateLoaderLayerInterfaceVersion(VkNegotiateLayerInterface *info) {
    if (!info || info->loaderLayerInterfaceVersion < 2) return VK_ERROR_INITIALIZATION_FAILED;
    info->loaderLayerInterfaceVersion = 2;
    info->pfnGetInstanceProcAddr = get_instance;
    info->pfnGetDeviceProcAddr = get_device;
    info->pfnGetPhysicalDeviceProcAddr = get_physical;
    return VK_SUCCESS;
}

__attribute__((destructor)) static void close_channel(void) {
    if (channel >= 0) close(channel);
}
