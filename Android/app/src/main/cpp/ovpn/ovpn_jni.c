/*
 * JNI wrapper for the Go OpenVPN core (libovpn.so).
 *
 * The Go core owns the OpenVPN protocol and answers DNS through Tor's DNSPort;
 * this shim only bridges it to the Java engine:
 *   - inbound IP packets are written straight to the VpnService tun fd,
 *   - a reader thread feeds packets read from that fd back into ovpn_write(),
 *   - logs and tunnel-lifecycle events are forwarded to OvpnNative callbacks.
 */

#include <jni.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <errno.h>
#include <poll.h>
#include <pthread.h>
#include <android/log.h>

#define LOG_TAG "OvpnJni"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)

typedef void (*ovpn_log_cb)(uintptr_t user, int level, const char* msg);
typedef void (*ovpn_packet_cb)(uintptr_t user, const uint8_t* data, int len);
typedef void (*ovpn_state_cb)(uintptr_t user, int state, const char* msg);

extern char* ovpn_start(char* configText, int socksPort, int dnsPort,
                        uintptr_t user, ovpn_log_cb logCb,
                        ovpn_packet_cb packetCb, ovpn_state_cb stateCb,
                        uintptr_t* outHandle);
extern char* ovpn_info(uintptr_t handle);
extern int ovpn_write(uintptr_t handle, uint8_t* data, int length);
extern void ovpn_stop(uintptr_t handle);
extern int ovpn_probe(char* configText, int socksPort, int timeoutMs,
                      uintptr_t user, ovpn_log_cb logCb);
extern void ovpn_free_string(char* s);
extern void ovpn_cancel(void);

typedef struct session_ctx {
    uintptr_t handle;
    int tun_fd;
    volatile int stop;
    int reader_started;
    pthread_t reader_thread;
    struct session_ctx* next;
} session_ctx;

static JavaVM* g_vm = NULL;
static jclass g_cls = NULL;
static jmethodID g_on_log = NULL;
static jmethodID g_on_state = NULL;
static pthread_mutex_t g_list_mu = PTHREAD_MUTEX_INITIALIZER;
static session_ctx* g_sessions = NULL;

static JNIEnv* get_env(int* attached) {
    JNIEnv* env = NULL;
    *attached = 0;
    if (g_vm == NULL) return NULL;
    jint res = (*g_vm)->GetEnv(g_vm, (void**)&env, JNI_VERSION_1_6);
    if (res == JNI_EDETACHED) {
        if ((*g_vm)->AttachCurrentThread(g_vm, &env, NULL) != JNI_OK) {
            return NULL;
        }
        *attached = 1;
    }
    return env;
}

static void call_log(uintptr_t user, int level, const char* msg) {
    if (msg == NULL || g_cls == NULL || g_on_log == NULL) return;
    int attached = 0;
    JNIEnv* env = get_env(&attached);
    if (env == NULL) return;
    jstring jmsg = (*env)->NewStringUTF(env, msg);
    if (jmsg != NULL) {
        (*env)->CallStaticVoidMethod(env, g_cls, g_on_log, (jint)level, jmsg);
        (*env)->DeleteLocalRef(env, jmsg);
        if ((*env)->ExceptionCheck(env)) (*env)->ExceptionClear(env);
    }
    if (attached) (*g_vm)->DetachCurrentThread(g_vm);
}

static void call_state(uintptr_t user, int state, const char* msg) {
    session_ctx* ctx = (session_ctx*)user;
    if (ctx == NULL || g_cls == NULL || g_on_state == NULL) return;
    int attached = 0;
    JNIEnv* env = get_env(&attached);
    if (env == NULL) return;
    jstring jmsg = (*env)->NewStringUTF(env, msg ? msg : "");
    if (jmsg != NULL) {
        (*env)->CallStaticVoidMethod(env, g_cls, g_on_state,
                                     (jlong)ctx->handle, (jint)state, jmsg);
        (*env)->DeleteLocalRef(env, jmsg);
        if ((*env)->ExceptionCheck(env)) (*env)->ExceptionClear(env);
    }
    if (attached) (*g_vm)->DetachCurrentThread(g_vm);
}

static void packet_callback(uintptr_t user, const uint8_t* data, int len) {
    session_ctx* ctx = (session_ctx*)user;
    if (ctx == NULL || data == NULL || len <= 0) return;
    if (ctx->stop) return;
    int fd = ctx->tun_fd;
    if (fd < 0) return; // TUN not attached yet (handshake pings are dropped)

    int off = 0;
    while (off < len && !ctx->stop) {
        ssize_t n = write(fd, data + off, (size_t)(len - off));
        if (n > 0) {
            off += (int)n;
        } else if (n < 0 && errno == EINTR) {
            continue;
        } else {
            break;
        }
    }
}

static void* reader_thread_func(void* arg) {
    session_ctx* ctx = (session_ctx*)arg;
    uint8_t* buf = (uint8_t*)malloc(65535);
    if (buf == NULL) return NULL;

    while (!ctx->stop) {
        struct pollfd pfd;
        pfd.fd = ctx->tun_fd;
        pfd.events = POLLIN;
        pfd.revents = 0;
        int pr = poll(&pfd, 1, 200);
        if (pr < 0) {
            if (errno == EINTR) continue;
            break;
        }
        if (pr == 0) continue;
        if (pfd.revents & (POLLERR | POLLHUP | POLLNVAL)) break;
        if (pfd.revents & POLLIN) {
            ssize_t n = read(ctx->tun_fd, buf, 65535);
            if (n > 0) {
                ovpn_write(ctx->handle, buf, (int)n);
            } else if (n < 0 && errno == EINTR) {
                continue;
            } else {
                break;
            }
        }
    }
    free(buf);
    return NULL;
}

static session_ctx* find_session(uintptr_t handle) {
    session_ctx* out = NULL;
    pthread_mutex_lock(&g_list_mu);
    for (session_ctx* c = g_sessions; c != NULL; c = c->next) {
        if (c->handle == handle) {
            out = c;
            break;
        }
    }
    pthread_mutex_unlock(&g_list_mu);
    return out;
}

JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM* vm, void* reserved) {
    (void)reserved;
    g_vm = vm;
    JNIEnv* env = NULL;
    if ((*vm)->GetEnv(vm, (void**)&env, JNI_VERSION_1_6) != JNI_OK) {
        return JNI_ERR;
    }
    jclass cls = (*env)->FindClass(env, "io/deltator/tunnel/OvpnNative");
    if (cls == NULL) {
        LOGE("OvpnNative class not found");
        return JNI_ERR;
    }
    g_cls = (jclass)(*env)->NewGlobalRef(env, cls);
    (*env)->DeleteLocalRef(env, cls);
    g_on_log = (*env)->GetStaticMethodID(env, g_cls, "onNativeLog", "(ILjava/lang/String;)V");
    g_on_state = (*env)->GetStaticMethodID(env, g_cls, "onNativeState", "(JILjava/lang/String;)V");
    if (g_on_log == NULL || g_on_state == NULL) {
        LOGE("OvpnNative callback methods not found");
        return JNI_ERR;
    }
    return JNI_VERSION_1_6;
}

JNIEXPORT jlong JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeConnect(
    JNIEnv* env, jclass clazz, jstring config, jint socksPort, jint dnsPort) {
    (void)clazz;
    if (config == NULL) return 0;

    session_ctx* ctx = (session_ctx*)calloc(1, sizeof(session_ctx));
    if (ctx == NULL) return 0;
    ctx->tun_fd = -1;

    const char* cfg = (*env)->GetStringUTFChars(env, config, NULL);
    if (cfg == NULL) {
        free(ctx);
        return 0;
    }
    char* copy = strdup(cfg);
    (*env)->ReleaseStringUTFChars(env, config, cfg);
    if (copy == NULL) {
        free(ctx);
        return 0;
    }

    uintptr_t handle = 0;
    char* err = ovpn_start(copy, (int)socksPort, (int)dnsPort,
                           (uintptr_t)ctx, call_log, packet_callback, call_state,
                           &handle);
    free(copy);

    if (err != NULL) {
        jclass ex = (*env)->FindClass(env, "java/lang/IllegalStateException");
        if (ex != NULL) {
            (*env)->ThrowNew(env, ex, err);
            (*env)->DeleteLocalRef(env, ex);
        }
        ovpn_free_string(err);
        free(ctx);
        return 0;
    }

    ctx->handle = handle;
    pthread_mutex_lock(&g_list_mu);
    ctx->next = g_sessions;
    g_sessions = ctx;
    pthread_mutex_unlock(&g_list_mu);
    return (jlong)handle;
}

JNIEXPORT jstring JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeInfo(JNIEnv* env, jclass clazz, jlong handle) {
    (void)clazz;
    char* info = ovpn_info((uintptr_t)handle);
    if (info == NULL) return (*env)->NewStringUTF(env, "");
    jstring out = (*env)->NewStringUTF(env, info);
    ovpn_free_string(info);
    return out;
}

JNIEXPORT void JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeAttachTun(
    JNIEnv* env, jclass clazz, jlong handle, jint fd) {
    (void)env;
    (void)clazz;
    session_ctx* ctx = find_session((uintptr_t)handle);
    if (ctx == NULL) return;
    ctx->tun_fd = (int)fd;
    if (!ctx->reader_started) {
        if (pthread_create(&ctx->reader_thread, NULL, reader_thread_func, ctx) == 0) {
            ctx->reader_started = 1;
        }
    }
}

JNIEXPORT void JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeStop(JNIEnv* env, jclass clazz, jlong handle) {
    (void)env;
    (void)clazz;
    session_ctx* target = NULL;

    pthread_mutex_lock(&g_list_mu);
    session_ctx** pp = &g_sessions;
    while (*pp != NULL) {
        if ((*pp)->handle == (uintptr_t)handle) {
            target = *pp;
            *pp = target->next;
            break;
        }
        pp = &(*pp)->next;
    }
    pthread_mutex_unlock(&g_list_mu);

    if (target == NULL) return;
    target->stop = 1;
    ovpn_stop((uintptr_t)handle);
    if (target->reader_started) {
        pthread_join(target->reader_thread, NULL);
    }
    free(target);
}

JNIEXPORT jint JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeProbe(
    JNIEnv* env, jclass clazz, jstring config, jint socksPort, jint timeoutMs) {
    (void)clazz;
    if (config == NULL) return -1;

    session_ctx ctx;
    memset(&ctx, 0, sizeof(ctx));
    ctx.tun_fd = -1;

    const char* cfg = (*env)->GetStringUTFChars(env, config, NULL);
    if (cfg == NULL) return -1;
    char* copy = strdup(cfg);
    (*env)->ReleaseStringUTFChars(env, config, cfg);
    if (copy == NULL) return -1;

    int result = ovpn_probe(copy, (int)socksPort, (int)timeoutMs,
                            (uintptr_t)&ctx, call_log);
    free(copy);
    return (jint)result;
}

JNIEXPORT void JNICALL
Java_io_deltator_tunnel_OvpnNative_nativeCancelConnect(JNIEnv* env, jclass clazz) {
    (void)env;
    (void)clazz;
    ovpn_cancel();
}
