package com.pcremote.product;

import android.content.ContentResolver;
import android.content.ContentValues;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.MediaStore;
import android.util.Base64;
import com.getcapacitor.JSArray;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.io.BufferedInputStream;
import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Enumeration;
import java.util.HashMap;
import java.util.Iterator;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicReference;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;
import org.json.JSONObject;

@CapacitorPlugin(name = "TlsTrust")
public class TlsTrustPlugin extends Plugin {

    private static final int MAX_JSON_RESPONSE_BYTES = 8 * 1024 * 1024;
    private static final int MAX_SINGLE_UPLOAD_BYTES = 26 * 1024 * 1024; // 25 MB single-shot fallback
    private static final int MAX_UPLOAD_CHUNK_BYTES = 10 * 1024 * 1024;  // Max 10 MB per streaming chunk
    private static final long MAX_STREAM_TRANSFER_BYTES = 1024L * 1024L * 1024L; // 1 GB (1024 MB)
    private static final ExecutorService HTTP_EXECUTOR = Executors.newCachedThreadPool();
    private static final SecureRandom SECURE_RANDOM = new SecureRandom();

    private final Object wsLock = new Object();
    private SSLSocket activeWsSocket;
    private OutputStream activeWsOut;
    private volatile boolean wsRunning = false;
    private volatile boolean wsClosedExplicitly = false;

    private static boolean isValidEndpoint(String endpoint) {
        return endpoint != null
            && (endpoint.equals("/health") || endpoint.startsWith("/api/"))
            && !endpoint.contains("..")
            && !endpoint.contains("\r")
            && !endpoint.contains("\n");
    }

    private static byte[] readStreamBounded(InputStream in, int maxBytes) throws IOException {
        if (in == null) return new byte[0];
        ByteArrayOutputStream baos = new ByteArrayOutputStream();
        byte[] buf = new byte[16384];
        int total = 0;
        int read;
        while ((read = in.read(buf)) != -1) {
            total += read;
            if (total > maxBytes) {
                throw new IOException("Response exceeds maximum allowed size");
            }
            baos.write(buf, 0, read);
        }
        return baos.toByteArray();
    }

    @PluginMethod
    public void getLanInfo(PluginCall call) {
        Set<String> prioritized = new LinkedHashSet<>();
        List<String> secondary = new ArrayList<>();
        try {
            Enumeration<NetworkInterface> nics = NetworkInterface.getNetworkInterfaces();
            if (nics != null) {
                for (NetworkInterface nic : Collections.list(nics)) {
                    if (nic == null || !nic.isUp() || nic.isLoopback() || nic.isVirtual()) {
                        continue;
                    }
                    String name = (nic.getName() != null ? nic.getName() : "").toLowerCase(Locale.ROOT);
                    if (name.startsWith("tun")
                        || name.startsWith("tap")
                        || name.startsWith("ppp")
                        || name.startsWith("rmnet")
                        || name.startsWith("ccmni")
                        || name.startsWith("clat")
                        || name.startsWith("dummy")
                        || name.startsWith("wg")) {
                        continue;
                    }
                    boolean isWifiOrEth = name.startsWith("wlan")
                        || name.startsWith("eth")
                        || name.startsWith("ap")
                        || name.startsWith("swlan");

                    Enumeration<InetAddress> addrs = nic.getInetAddresses();
                    if (addrs == null) continue;
                    for (InetAddress addr : Collections.list(addrs)) {
                        if (addr instanceof Inet4Address && !addr.isLoopbackAddress() && !addr.isLinkLocalAddress()) {
                            String hostAddr = addr.getHostAddress();
                            if (hostAddr != null && PinnedCertStore.isPrivateLanHost(hostAddr) && !"127.0.0.1".equals(hostAddr)) {
                                if (isWifiOrEth) {
                                    prioritized.add(hostAddr);
                                } else {
                                    secondary.add(hostAddr);
                                }
                            }
                        }
                    }
                }
            }
        } catch (Exception ignored) {
            // Fall back cleanly if interface enumeration is restricted
        }

        prioritized.addAll(secondary);
        JSArray arr = new JSArray();
        for (String ip : prioritized) {
            arr.put(ip);
        }
        call.resolve(new JSObject().put("ips", arr));
    }

    @PluginMethod
    public void setPinnedHosts(PluginCall call) {
        JSObject pinsObj = call.getObject("pins");
        Map<String, String> pins = new HashMap<>();
        if (pinsObj != null) {
            Iterator<String> keys = pinsObj.keys();
            while (keys.hasNext()) {
                String host = keys.next();
                String fp = pinsObj.getString(host);
                if (fp != null) {
                    pins.put(host, fp);
                }
            }
        }
        PinnedCertStore.replaceAllPins(getContext(), pins);
        call.resolve(new JSObject().put("count", pins.size()));
    }

    @PluginMethod
    public void pinHost(PluginCall call) {
        String ip = call.getString("ip");
        String fp = call.getString("fingerprint");
        if (!PinnedCertStore.isPrivateLanHost(ip) || PinnedCertStore.normalizeFingerprint(fp) == null) {
            call.reject("Host LAN o huella SHA-256 inválidos.");
            return;
        }
        PinnedCertStore.pinHost(getContext(), ip, fp);
        call.resolve(new JSObject().put("pinned", true));
    }

    @PluginMethod
    public void probeHost(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        boolean autoPin = Boolean.TRUE.equals(call.getBoolean("autoPin", false));
        Integer timeoutObj = call.getInt("timeoutMs", 1100);
        int connectTimeoutMs = timeoutObj != null ? Math.max(400, Math.min(timeoutObj, 10000)) : 1100;
        int readTimeoutMs = Math.max(connectTimeoutMs, 1400);
        String nonce = call.getString("nonce");
        if (nonce != null) {
            nonce = nonce.trim();
            if (!nonce.matches("^[A-Za-z0-9_-]{32,128}$")) {
                call.resolve(new JSObject().put("found", false));
                return;
            }
        }

        if (!PinnedCertStore.isPrivateLanHost(ip) || port < 1 || port > 65535) {
            call.resolve(new JSObject().put("found", false));
            return;
        }

        final String cleanIp = ip.trim();
        final String validNonce = nonce;
        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            try {
                AtomicReference<String> serverFp = new AtomicReference<>(null);
                X509TrustManager probeTm = new X509TrustManager() {
                    @Override
                    public void checkClientTrusted(X509Certificate[] chain, String authType) {}

                    @Override
                    public void checkServerTrusted(X509Certificate[] chain, String authType) {
                        if (chain != null && chain.length > 0 && chain[0] != null) {
                            try {
                                serverFp.set(PinnedCertStore.sha256Hex(chain[0].getEncoded()));
                            } catch (Exception ignored) {}
                        }
                    }

                    @Override
                    public X509Certificate[] getAcceptedIssuers() {
                        return new X509Certificate[0];
                    }
                };

                SSLContext sslCtx = SSLContext.getInstance("TLS");
                sslCtx.init(null, new TrustManager[] { probeTm }, null);

                String discoverPath = (validNonce != null && !validNonce.isEmpty())
                    ? "/api/discover?nonce=" + validNonce
                    : "/api/discover";
                URL url = new URL("https://" + cleanIp + ":" + port + discoverPath);
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(connectTimeoutMs);
                conn.setReadTimeout(readTimeoutMs);
                conn.setRequestMethod("GET");

                int code = conn.getResponseCode();
                if (code < 200 || code >= 300) {
                    call.resolve(new JSObject().put("found", false));
                    return;
                }

                StringBuilder body = new StringBuilder();
                try (BufferedReader reader = new BufferedReader(
                    new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8)
                )) {
                    String line;
                    while ((line = reader.readLine()) != null) {
                        body.append(line);
                    }
                }

                JSONObject json = new JSONObject(body.toString());
                if (!"PCRemoteHub".equals(json.optString("product"))) {
                    call.resolve(new JSObject().put("found", false));
                    return;
                }

                String fp = serverFp.get();
                if (autoPin && fp != null) {
                    PinnedCertStore.pinHost(getContext(), cleanIp, fp);
                }

                JSObject res = new JSObject();
                res.put("found", true);
                res.put("hostname", json.optString("hostname", cleanIp));
                // Always return the actual reachable IP that answered the TLS socket
                res.put("ip", cleanIp);
                res.put("port", json.optInt("port", port));
                res.put("version", json.optString("version", ""));
                res.put("fingerprint", fp != null ? fp : json.optString("fingerprint", ""));
                res.put("proof", json.optString("proof", ""));
                call.resolve(res);
            } catch (Exception ex) {
                call.resolve(new JSObject().put("found", false));
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    @PluginMethod
    public void requestJson(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String endpoint = call.getString("endpoint");
        String method = call.getString("method", "POST");
        String token = call.getString("token", "");
        String bodyJson = call.getString("bodyJson");
        Integer timeoutObj = call.getInt("timeoutMs", 8000);
        int timeoutMs = timeoutObj != null ? Math.max(1000, Math.min(timeoutObj, 60000)) : 8000;

        if (!PinnedCertStore.isPrivateLanHost(ip) || port < 1 || port > 65535 || !isValidEndpoint(endpoint)) {
            call.reject("Parámetros de destino inválidos.");
            return;
        }
        String cleanMethod = "GET".equalsIgnoreCase(method) ? "GET" : "POST";

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            try {
                String cleanIp = ip.trim();
                SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), cleanIp);
                URL url = new URL("https://" + cleanIp + ":" + port + endpoint);
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(timeoutMs);
                conn.setReadTimeout(timeoutMs);
                conn.setRequestMethod(cleanMethod);
                conn.setRequestProperty("Accept", "application/json");
                if (token != null && !token.trim().isEmpty()) {
                    conn.setRequestProperty("Authorization", "Bearer " + token.trim());
                }

                if ("POST".equals(cleanMethod)) {
                    byte[] payload = (bodyJson != null ? bodyJson : "{}").getBytes(StandardCharsets.UTF_8);
                    conn.setDoOutput(true);
                    conn.setRequestProperty("Content-Type", "application/json; charset=utf-8");
                    conn.setFixedLengthStreamingMode(payload.length);
                    try (OutputStream out = conn.getOutputStream()) {
                        out.write(payload);
                        out.flush();
                    }
                }

                int status = conn.getResponseCode();
                InputStream respStream = (status >= 200 && status < 400)
                    ? conn.getInputStream()
                    : conn.getErrorStream();
                byte[] bytes = readStreamBounded(respStream, MAX_JSON_RESPONSE_BYTES);
                String text = new String(bytes, StandardCharsets.UTF_8);

                JSObject res = new JSObject();
                res.put("status", status);
                res.put("body", text);
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error TLS/red al conectar con el PC: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    @PluginMethod
    public void uploadFile(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String token = call.getString("token", "");
        String root = call.getString("root", "received");
        String relPath = call.getString("path", "");
        String fileName = call.getString("fileName", "archivo.bin");
        String mimeType = call.getString("mimeType", "application/octet-stream");
        String base64Data = call.getString("base64Data");
        Integer timeoutObj = call.getInt("timeoutMs", 120000);
        int timeoutMs = timeoutObj != null ? Math.max(5000, Math.min(timeoutObj, 300000)) : 120000;

        if (!PinnedCertStore.isPrivateLanHost(ip) || port < 1 || port > 65535 || base64Data == null) {
            call.reject("Parámetros de carga inválidos.");
            return;
        }

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            try {
                byte[] fileBytes = Base64.decode(base64Data, Base64.DEFAULT);
                if (fileBytes.length > MAX_SINGLE_UPLOAD_BYTES) {
                    call.reject("El archivo requiere subida por fragmentos.");
                    return;
                }

                String cleanIp = ip.trim();
                String safeName = (fileName != null ? fileName : "archivo.bin").replaceAll("[\\r\\n\"\\\\/]", "_");
                String safeMime = (mimeType != null && !mimeType.trim().isEmpty())
                    ? mimeType.replaceAll("[\\r\\n]", "")
                    : "application/octet-stream";
                String safeRoot = (root != null ? root : "received").replaceAll("[\\r\\n]", "");
                String safePath = (relPath != null ? relPath : "").replaceAll("[\\r\\n]", "");

                String boundary = "----PCRemoteBoundary" + UUID.randomUUID().toString().replace("-", "");
                StringBuilder preParts = new StringBuilder();
                preParts.append("--").append(boundary).append("\r\n")
                    .append("Content-Disposition: form-data; name=\"root\"\r\n\r\n")
                    .append(safeRoot).append("\r\n");
                if (!safePath.isEmpty()) {
                    preParts.append("--").append(boundary).append("\r\n")
                        .append("Content-Disposition: form-data; name=\"path\"\r\n\r\n")
                        .append(safePath).append("\r\n");
                }
                preParts.append("--").append(boundary).append("\r\n")
                    .append("Content-Disposition: form-data; name=\"file\"; filename=\"").append(safeName).append("\"\r\n")
                    .append("Content-Type: ").append(safeMime).append("\r\n\r\n");

                byte[] headerBytes = preParts.toString().getBytes(StandardCharsets.UTF_8);
                byte[] footerBytes = ("\r\n--" + boundary + "--\r\n").getBytes(StandardCharsets.UTF_8);

                SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), cleanIp);
                URL url = new URL("https://" + cleanIp + ":" + port + "/api/files/upload");
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(timeoutMs);
                conn.setRequestMethod("POST");
                conn.setDoOutput(true);
                conn.setRequestProperty("Authorization", "Bearer " + (token != null ? token.trim() : ""));
                conn.setRequestProperty("Content-Type", "multipart/form-data; boundary=" + boundary);
                conn.setFixedLengthStreamingMode(headerBytes.length + fileBytes.length + footerBytes.length);

                try (OutputStream out = conn.getOutputStream()) {
                    out.write(headerBytes);
                    out.write(fileBytes);
                    out.write(footerBytes);
                    out.flush();
                }

                int status = conn.getResponseCode();
                InputStream respStream = (status >= 200 && status < 400)
                    ? conn.getInputStream()
                    : conn.getErrorStream();
                byte[] respBytes = readStreamBounded(respStream, MAX_JSON_RESPONSE_BYTES);
                JSObject res = new JSObject();
                res.put("status", status);
                res.put("body", new String(respBytes, StandardCharsets.UTF_8));
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error al subir archivo al PC: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    @PluginMethod
    public void downloadFile(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String token = call.getString("token", "");
        String root = call.getString("root", "received");
        String relPath = call.getString("path");
        Integer timeoutObj = call.getInt("timeoutMs", 120000);
        int timeoutMs = timeoutObj != null ? Math.max(5000, Math.min(timeoutObj, 300000)) : 120000;

        if (!PinnedCertStore.isPrivateLanHost(ip) || port < 1 || port > 65535 || relPath == null || relPath.isEmpty()) {
            call.reject("Parámetros de descarga inválidos.");
            return;
        }

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            try {
                String cleanIp = ip.trim();
                String encodedRoot = URLEncoder.encode(root != null ? root : "received", "UTF-8");
                String encodedPath = URLEncoder.encode(relPath, "UTF-8");
                SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), cleanIp);
                URL url = new URL("https://" + cleanIp + ":" + port + "/api/files/download?root=" + encodedRoot + "&path=" + encodedPath);
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(timeoutMs);
                conn.setRequestMethod("GET");
                conn.setRequestProperty("Authorization", "Bearer " + (token != null ? token.trim() : ""));

                int status = conn.getResponseCode();
                if (status < 200 || status >= 300) {
                    byte[] errBytes = readStreamBounded(conn.getErrorStream(), 65536);
                    JSObject res = new JSObject();
                    res.put("status", status);
                    res.put("errorBody", new String(errBytes, StandardCharsets.UTF_8));
                    call.resolve(res);
                    return;
                }

                byte[] fileBytes = readStreamBounded(conn.getInputStream(), MAX_SINGLE_UPLOAD_BYTES);
                String contentType = conn.getContentType();
                JSObject res = new JSObject();
                res.put("status", status);
                res.put("contentType", contentType != null ? contentType : "application/octet-stream");
                res.put("base64Data", Base64.encodeToString(fileBytes, Base64.NO_WRAP));
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error al descargar archivo del PC: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    @PluginMethod
    public void uploadChunk(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String token = call.getString("token", "");
        String uploadId = call.getString("uploadId");
        String offsetStr = call.getString("offset", "0");
        String base64Chunk = call.getString("base64Chunk");
        Integer timeoutObj = call.getInt("timeoutMs", 90000);
        int timeoutMs = timeoutObj != null ? Math.max(5000, Math.min(timeoutObj, 300000)) : 90000;

        long offset;
        try {
            offset = Long.parseLong(offsetStr != null ? offsetStr.trim() : "0");
        } catch (NumberFormatException e) {
            call.reject("Desplazamiento de fragmento inválido.");
            return;
        }

        if (!PinnedCertStore.isPrivateLanHost(ip)
            || port < 1
            || port > 65535
            || uploadId == null
            || !uploadId.matches("^[0-9a-fA-F]{16,64}$")
            || offset < 0
            || offset > MAX_STREAM_TRANSFER_BYTES
            || base64Chunk == null) {
            call.reject("Parámetros de fragmento inválidos.");
            return;
        }

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            try {
                byte[] chunkBytes = Base64.decode(base64Chunk, Base64.DEFAULT);
                if (chunkBytes.length == 0 || chunkBytes.length > MAX_UPLOAD_CHUNK_BYTES) {
                    call.reject("Tamaño de fragmento fuera de rango.");
                    return;
                }

                String cleanIp = ip.trim();
                SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), cleanIp);
                URL url = new URL(
                    "https://" + cleanIp + ":" + port + "/api/files/upload/chunk?uploadId=" + uploadId + "&offset=" + offset
                );
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(timeoutMs);
                conn.setRequestMethod("POST");
                conn.setDoOutput(true);
                conn.setRequestProperty("Authorization", "Bearer " + (token != null ? token.trim() : ""));
                conn.setRequestProperty("Content-Type", "application/octet-stream");
                conn.setFixedLengthStreamingMode(chunkBytes.length);

                try (OutputStream out = conn.getOutputStream()) {
                    out.write(chunkBytes);
                    out.flush();
                }

                int status = conn.getResponseCode();
                InputStream respStream = (status >= 200 && status < 400)
                    ? conn.getInputStream()
                    : conn.getErrorStream();
                byte[] respBytes = readStreamBounded(respStream, MAX_JSON_RESPONSE_BYTES);
                JSObject res = new JSObject();
                res.put("status", status);
                res.put("body", new String(respBytes, StandardCharsets.UTF_8));
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error al enviar fragmento al PC: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    private void emitTransferProgress(String kind, int percent) {
        JSObject evt = new JSObject();
        evt.put("kind", kind);
        evt.put("percent", Math.max(0, Math.min(100, percent)));
        notifyListeners("transferProgress", evt);
    }

    @PluginMethod
    public void downloadFileToDevice(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String token = call.getString("token", "");
        String root = call.getString("root", "downloads");
        String relPath = call.getString("path");
        String fileName = call.getString("fileName", "archivo_descargado");

        if (!PinnedCertStore.isPrivateLanHost(ip) || port < 1 || port > 65535 || relPath == null || relPath.isEmpty()) {
            call.reject("Parámetros de descarga inválidos.");
            return;
        }

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection conn = null;
            ContentResolver resolver = getContext().getContentResolver();
            Uri mediaUri = null;
            File fallbackFile = null;
            boolean completed = false;
            try {
                String cleanIp = ip.trim();
                String safeName = (fileName != null && !fileName.trim().isEmpty() ? fileName.trim() : "archivo.bin")
                    .replaceAll("[\\r\\n\"\\\\/:*?<>|]", "_");
                String encodedRoot = URLEncoder.encode(root != null ? root : "downloads", "UTF-8");
                String encodedPath = URLEncoder.encode(relPath, "UTF-8");

                SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), cleanIp);
                URL url = new URL(
                    "https://" + cleanIp + ":" + port + "/api/files/download?root=" + encodedRoot + "&path=" + encodedPath
                );
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(120000);
                conn.setRequestMethod("GET");
                conn.setRequestProperty("Authorization", "Bearer " + (token != null ? token.trim() : ""));

                int status = conn.getResponseCode();
                if (status < 200 || status >= 300) {
                    byte[] errBytes = readStreamBounded(conn.getErrorStream(), 65536);
                    JSObject res = new JSObject();
                    res.put("status", status);
                    res.put("errorBody", new String(errBytes, StandardCharsets.UTF_8));
                    call.resolve(res);
                    return;
                }

                long totalLen = conn.getContentLengthLong();
                String contentType = conn.getContentType();
                if (contentType == null || contentType.trim().isEmpty()) {
                    contentType = "application/octet-stream";
                }

                OutputStream destOut;
                String displayLocation;
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    ContentValues values = new ContentValues();
                    values.put(MediaStore.MediaColumns.DISPLAY_NAME, safeName);
                    values.put(MediaStore.MediaColumns.MIME_TYPE, contentType);
                    values.put(MediaStore.MediaColumns.RELATIVE_PATH, Environment.DIRECTORY_DOWNLOADS + "/PC Remote Hub");
                    values.put(MediaStore.MediaColumns.IS_PENDING, 1);
                    mediaUri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values);
                    if (mediaUri == null) {
                        throw new IOException("No se pudo crear el archivo en Descargas.");
                    }
                    destOut = resolver.openOutputStream(mediaUri);
                    if (destOut == null) {
                        throw new IOException("No se pudo abrir el flujo de escritura en Descargas.");
                    }
                    displayLocation = "Descargas/PC Remote Hub/" + safeName;
                } else {
                    File baseDir = getContext().getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS);
                    if (baseDir != null && !baseDir.exists()) {
                        //noinspection ResultOfMethodCallIgnored
                        baseDir.mkdirs();
                    }
                    fallbackFile = new File(baseDir, safeName);
                    destOut = new FileOutputStream(fallbackFile);
                    displayLocation = fallbackFile.getAbsolutePath();
                }

                long written = 0;
                long lastEmitMs = 0;
                emitTransferProgress("download", 0);
                try (InputStream in = new BufferedInputStream(conn.getInputStream(), 65536);
                     OutputStream out = destOut) {
                    byte[] buf = new byte[65536];
                    int read;
                    while ((read = in.read(buf)) != -1) {
                        out.write(buf, 0, read);
                        written += read;
                        if (totalLen > 0) {
                            long now = System.currentTimeMillis();
                            if (now - lastEmitMs >= 140) {
                                lastEmitMs = now;
                                int pct = (int) Math.min(99L, (written * 100L) / totalLen);
                                emitTransferProgress("download", pct);
                            }
                        }
                    }
                    out.flush();
                }

                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && mediaUri != null) {
                    ContentValues doneValues = new ContentValues();
                    doneValues.put(MediaStore.MediaColumns.IS_PENDING, 0);
                    resolver.update(mediaUri, doneValues, null, null);
                }

                completed = true;
                emitTransferProgress("download", 100);
                JSObject res = new JSObject();
                res.put("status", 200);
                res.put("savedLocation", displayLocation);
                res.put("size", written);
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error al guardar archivo en el teléfono: " + ex.getMessage());
            } finally {
                if (!completed) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && mediaUri != null) {
                        try { resolver.delete(mediaUri, null, null); } catch (Exception ignored) {}
                    } else if (fallbackFile != null && fallbackFile.exists()) {
                        //noinspection ResultOfMethodCallIgnored
                        fallbackFile.delete();
                    }
                }
                if (conn != null) {
                    conn.disconnect();
                }
            }
        });
    }

    @PluginMethod
    public void bridgeFile(PluginCall call) {
        String sourceIp = call.getString("sourceIp");
        Integer sourcePortObj = call.getInt("sourcePort", 5050);
        int sourcePort = sourcePortObj != null ? sourcePortObj : 5050;
        String sourceToken = call.getString("sourceToken", "");
        String sourceRoot = call.getString("sourceRoot", "downloads");
        String sourcePath = call.getString("sourcePath");

        String targetIp = call.getString("targetIp");
        Integer targetPortObj = call.getInt("targetPort", 5050);
        int targetPort = targetPortObj != null ? targetPortObj : 5050;
        String targetToken = call.getString("targetToken", "");
        String targetRoot = call.getString("targetRoot", "received");
        String targetPath = call.getString("targetPath", "");
        String fileName = call.getString("fileName", "archivo.bin");

        if (!PinnedCertStore.isPrivateLanHost(sourceIp)
            || !PinnedCertStore.isPrivateLanHost(targetIp)
            || sourcePort < 1 || sourcePort > 65535
            || targetPort < 1 || targetPort > 65535
            || sourcePath == null || sourcePath.isEmpty()) {
            call.reject("Parámetros de transferencia entre PCs inválidos.");
            return;
        }

        HTTP_EXECUTOR.execute(() -> {
            HttpsURLConnection srcConn = null;
            HttpsURLConnection dstConn = null;
            try {
                String cleanSrcIp = sourceIp.trim();
                String cleanDstIp = targetIp.trim();
                String encodedRoot = URLEncoder.encode(sourceRoot != null ? sourceRoot : "downloads", "UTF-8");
                String encodedPath = URLEncoder.encode(sourcePath, "UTF-8");

                SSLContext srcSsl = PinnedCertStore.createPinnedSslContext(getContext(), cleanSrcIp);
                URL srcUrl = new URL(
                    "https://" + cleanSrcIp + ":" + sourcePort + "/api/files/download?root=" + encodedRoot + "&path=" + encodedPath
                );
                srcConn = (HttpsURLConnection) srcUrl.openConnection();
                srcConn.setSSLSocketFactory(srcSsl.getSocketFactory());
                srcConn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                srcConn.setConnectTimeout(15000);
                srcConn.setReadTimeout(120000);
                srcConn.setRequestMethod("GET");
                srcConn.setRequestProperty("Authorization", "Bearer " + (sourceToken != null ? sourceToken.trim() : ""));

                int srcStatus = srcConn.getResponseCode();
                if (srcStatus < 200 || srcStatus >= 300) {
                    JSObject res = new JSObject();
                    res.put("status", srcStatus);
                    res.put("body", "{\"success\":false,\"message\":\"No se pudo leer el archivo del PC origen.\"}");
                    call.resolve(res);
                    return;
                }

                long fileLen = srcConn.getContentLengthLong();
                if (fileLen > MAX_STREAM_TRANSFER_BYTES) {
                    call.reject("El archivo supera el límite de 1 GB del modo puente.");
                    return;
                }

                String safeName = (fileName != null ? fileName : "archivo.bin").replaceAll("[\\r\\n\"\\\\/]", "_");
                String safeMime = srcConn.getContentType();
                if (safeMime == null || safeMime.trim().isEmpty()) {
                    safeMime = "application/octet-stream";
                } else {
                    safeMime = safeMime.replaceAll("[\\r\\n]", "");
                }
                String safeDstRoot = (targetRoot != null ? targetRoot : "received").replaceAll("[\\r\\n]", "");
                String safeDstPath = (targetPath != null ? targetPath : "").replaceAll("[\\r\\n]", "");

                String boundary = "----PCRemoteBridge" + UUID.randomUUID().toString().replace("-", "");
                StringBuilder preParts = new StringBuilder();
                preParts.append("--").append(boundary).append("\r\n")
                    .append("Content-Disposition: form-data; name=\"root\"\r\n\r\n")
                    .append(safeDstRoot).append("\r\n");
                if (!safeDstPath.isEmpty()) {
                    preParts.append("--").append(boundary).append("\r\n")
                        .append("Content-Disposition: form-data; name=\"path\"\r\n\r\n")
                        .append(safeDstPath).append("\r\n");
                }
                preParts.append("--").append(boundary).append("\r\n")
                    .append("Content-Disposition: form-data; name=\"file\"; filename=\"").append(safeName).append("\"\r\n")
                    .append("Content-Type: ").append(safeMime).append("\r\n\r\n");

                byte[] headerBytes = preParts.toString().getBytes(StandardCharsets.UTF_8);
                byte[] footerBytes = ("\r\n--" + boundary + "--\r\n").getBytes(StandardCharsets.UTF_8);

                SSLContext dstSsl = PinnedCertStore.createPinnedSslContext(getContext(), cleanDstIp);
                URL dstUrl = new URL("https://" + cleanDstIp + ":" + targetPort + "/api/files/upload");
                dstConn = (HttpsURLConnection) dstUrl.openConnection();
                dstConn.setSSLSocketFactory(dstSsl.getSocketFactory());
                dstConn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                dstConn.setConnectTimeout(15000);
                dstConn.setReadTimeout(300000);
                dstConn.setRequestMethod("POST");
                dstConn.setDoOutput(true);
                dstConn.setRequestProperty("Authorization", "Bearer " + (targetToken != null ? targetToken.trim() : ""));
                dstConn.setRequestProperty("Content-Type", "multipart/form-data; boundary=" + boundary);

                if (fileLen >= 0) {
                    dstConn.setFixedLengthStreamingMode((long) headerBytes.length + fileLen + (long) footerBytes.length);
                } else {
                    dstConn.setChunkedStreamingMode(65536);
                }

                long streamed = 0;
                long lastEmitMs = 0;
                emitTransferProgress("bridge", 2);
                try (InputStream srcIn = new BufferedInputStream(srcConn.getInputStream(), 65536);
                     OutputStream dstOut = dstConn.getOutputStream()) {
                    dstOut.write(headerBytes);
                    byte[] buf = new byte[65536];
                    int read;
                    while ((read = srcIn.read(buf)) != -1) {
                        streamed += read;
                        if (streamed > MAX_STREAM_TRANSFER_BYTES) {
                            throw new IOException("El archivo supera el límite de 1 GB.");
                        }
                        dstOut.write(buf, 0, read);
                        if (fileLen > 0) {
                            long now = System.currentTimeMillis();
                            if (now - lastEmitMs >= 140) {
                                lastEmitMs = now;
                                int pct = (int) Math.min(98L, (streamed * 100L) / fileLen);
                                emitTransferProgress("bridge", pct);
                            }
                        }
                    }
                    dstOut.write(footerBytes);
                    dstOut.flush();
                }

                int dstStatus = dstConn.getResponseCode();
                InputStream respStream = (dstStatus >= 200 && dstStatus < 400)
                    ? dstConn.getInputStream()
                    : dstConn.getErrorStream();
                byte[] respBytes = readStreamBounded(respStream, MAX_JSON_RESPONSE_BYTES);
                emitTransferProgress("bridge", 100);

                JSObject res = new JSObject();
                res.put("status", dstStatus);
                res.put("body", new String(respBytes, StandardCharsets.UTF_8));
                call.resolve(res);
            } catch (Exception ex) {
                call.reject("Error en puente PC a PC: " + ex.getMessage());
            } finally {
                if (srcConn != null) srcConn.disconnect();
                if (dstConn != null) dstConn.disconnect();
            }
        });
    }

    @PluginMethod
    public void connectDesktopWs(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String pathAndQuery = call.getString("pathAndQuery");

        if (!PinnedCertStore.isPrivateLanHost(ip)
            || port < 1
            || port > 65535
            || pathAndQuery == null
            || !pathAndQuery.startsWith("/api/desktop/ws?")
            || pathAndQuery.contains("\r")
            || pathAndQuery.contains("\n")) {
            call.reject("Parámetros WebSocket inválidos.");
            return;
        }

        closeActiveWsInternal();
        wsClosedExplicitly = false;
        call.resolve(new JSObject().put("connecting", true));

        HTTP_EXECUTOR.execute(() -> runPinnedDesktopWebSocket(ip.trim(), port, pathAndQuery));
    }

    @PluginMethod
    public void sendDesktopWs(PluginCall call) {
        String text = call.getString("text");
        if (text == null) {
            call.resolve(new JSObject().put("sent", false));
            return;
        }
        HTTP_EXECUTOR.execute(() -> {
            try {
                sendWsFrame(0x1, text.getBytes(StandardCharsets.UTF_8));
                call.resolve(new JSObject().put("sent", true));
            } catch (Exception ex) {
                call.resolve(new JSObject().put("sent", false));
            }
        });
    }

    @PluginMethod
    public void closeDesktopWs(PluginCall call) {
        closeActiveWsInternal();
        call.resolve(new JSObject().put("closed", true));
    }

    private void emitDesktopStatus(String status) {
        JSObject evt = new JSObject();
        evt.put("status", status);
        notifyListeners("desktopStatus", evt);
    }

    private void closeActiveWsInternal() {
        wsClosedExplicitly = true;
        wsRunning = false;
        synchronized (wsLock) {
            if (activeWsSocket != null) {
                try {
                    activeWsSocket.close();
                } catch (Exception ignored) {}
                activeWsSocket = null;
                activeWsOut = null;
            }
        }
    }

    private void sendWsFrame(int opcode, byte[] payload) throws IOException {
        synchronized (wsLock) {
            if (activeWsOut == null || !wsRunning) {
                throw new IOException("WebSocket not connected");
            }
            ByteArrayOutputStream frame = new ByteArrayOutputStream(payload.length + 14);
            frame.write(0x80 | (opcode & 0x0F)); // FIN + opcode
            int len = payload.length;
            if (len <= 125) {
                frame.write(0x80 | len); // Masked
            } else if (len <= 65535) {
                frame.write(0x80 | 126);
                frame.write((len >>> 8) & 0xFF);
                frame.write(len & 0xFF);
            } else {
                frame.write(0x80 | 127);
                for (int shift = 56; shift >= 0; shift -= 8) {
                    frame.write((int) (((long) len >>> shift) & 0xFF));
                }
            }
            byte[] mask = new byte[4];
            SECURE_RANDOM.nextBytes(mask);
            frame.write(mask);
            for (int i = 0; i < len; i++) {
                frame.write(payload[i] ^ mask[i & 3]);
            }
            activeWsOut.write(frame.toByteArray());
            activeWsOut.flush();
        }
    }

    private void runPinnedDesktopWebSocket(String ip, int port, String pathAndQuery) {
        SSLSocket socket = null;
        try {
            SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), ip);
            socket = (SSLSocket) sslCtx.getSocketFactory().createSocket();
            socket.connect(new InetSocketAddress(ip, port), 5000);
            socket.setTcpNoDelay(true);
            socket.setSoTimeout(30000);
            socket.startHandshake();

            byte[] keyBytes = new byte[16];
            SECURE_RANDOM.nextBytes(keyBytes);
            String wsKey = Base64.encodeToString(keyBytes, Base64.NO_WRAP);

            OutputStream out = socket.getOutputStream();
            String handshake =
                "GET " + pathAndQuery + " HTTP/1.1\r\n" +
                "Host: " + ip + ":" + port + "\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Origin: https://localhost\r\n" +
                "Sec-WebSocket-Key: " + wsKey + "\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n";
            out.write(handshake.getBytes(StandardCharsets.US_ASCII));
            out.flush();

            BufferedInputStream bis = new BufferedInputStream(socket.getInputStream(), 65536);
            String statusLine = readHttpLine(bis);
            if (statusLine == null || !statusLine.contains("101")) {
                throw new IOException("WebSocket upgrade failed: " + statusLine);
            }
            while (true) {
                String hdr = readHttpLine(bis);
                if (hdr == null || hdr.isEmpty()) break;
            }

            synchronized (wsLock) {
                activeWsSocket = socket;
                activeWsOut = out;
                wsRunning = true;
            }
            emitDesktopStatus("live");

            DataInputStream dis = new DataInputStream(bis);
            ByteArrayOutputStream fragmentBuf = new ByteArrayOutputStream();
            int fragmentedOpcode = -1;

            while (wsRunning) {
                int b0 = dis.readUnsignedByte();
                int b1 = dis.readUnsignedByte();
                boolean fin = (b0 & 0x80) != 0;
                int opcode = b0 & 0x0F;
                boolean masked = (b1 & 0x80) != 0;
                long payloadLen = b1 & 0x7F;
                if (payloadLen == 126) {
                    payloadLen = dis.readUnsignedShort();
                } else if (payloadLen == 127) {
                    payloadLen = dis.readLong();
                }
                if (payloadLen < 0 || payloadLen > 8 * 1024 * 1024) {
                    throw new IOException("WebSocket frame too large");
                }
                byte[] maskKey = null;
                if (masked) {
                    maskKey = new byte[4];
                    dis.readFully(maskKey);
                }
                byte[] data = new byte[(int) payloadLen];
                dis.readFully(data);
                if (masked && maskKey != null) {
                    for (int i = 0; i < data.length; i++) {
                        data[i] = (byte) (data[i] ^ maskKey[i & 3]);
                    }
                }

                if (opcode == 0x8) {
                    // Close frame
                    break;
                } else if (opcode == 0x9) {
                    // Ping -> reply Pong
                    sendWsFrame(0xA, data);
                    continue;
                } else if (opcode == 0xA) {
                    // Pong
                    continue;
                }

                if (opcode != 0x0) {
                    fragmentBuf.reset();
                    fragmentedOpcode = opcode;
                }
                fragmentBuf.write(data);

                if (fin && fragmentedOpcode == 0x2) {
                    byte[] frameBytes = fragmentBuf.toByteArray();
                    fragmentBuf.reset();
                    fragmentedOpcode = -1;
                    JSObject frameEvt = new JSObject();
                    frameEvt.put("data", Base64.encodeToString(frameBytes, Base64.NO_WRAP));
                    notifyListeners("desktopFrame", frameEvt);
                }
            }

            emitDesktopStatus("closed");
        } catch (Exception ex) {
            if (!wsClosedExplicitly) {
                emitDesktopStatus("error");
            }
        } finally {
            synchronized (wsLock) {
                if (activeWsSocket == socket) {
                    activeWsSocket = null;
                    activeWsOut = null;
                    wsRunning = false;
                }
            }
            if (socket != null) {
                try {
                    socket.close();
                } catch (Exception ignored) {}
            }
        }
    }

    private static String readHttpLine(InputStream in) throws IOException {
        ByteArrayOutputStream line = new ByteArrayOutputStream(128);
        int prev = -1;
        int cur;
        while ((cur = in.read()) != -1) {
            if (cur == '\n') {
                byte[] bytes = line.toByteArray();
                int len = bytes.length;
                if (len > 0 && bytes[len - 1] == '\r') len--;
                return new String(bytes, 0, len, StandardCharsets.US_ASCII);
            }
            line.write(cur);
            prev = cur;
            if (line.size() > 8192) {
                throw new IOException("HTTP header line too long");
            }
        }
        return (prev == -1 && line.size() == 0) ? null : line.toString("US-ASCII");
    }

    private static final String WS_MAGIC_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private final Object proxyLock = new Object();
    private ServerSocket activeProxyServer;
    private Socket activeProxyClient;
    private SSLSocket activeProxyUpstream;

    @PluginMethod
    public void startDesktopProxy(PluginCall call) {
        String ip = call.getString("ip");
        Integer portObj = call.getInt("port", 5050);
        int port = portObj != null ? portObj : 5050;
        String pathAndQuery = call.getString("pathAndQuery");

        if (!PinnedCertStore.isPrivateLanHost(ip)
            || port < 1
            || port > 65535
            || pathAndQuery == null
            || !pathAndQuery.startsWith("/api/desktop/ws?")
            || pathAndQuery.contains("\r")
            || pathAndQuery.contains("\n")) {
            call.reject("Parámetros WebSocket inválidos.");
            return;
        }

        closeDesktopProxyInternal();

        try {
            byte[] secretBytes = new byte[32];
            SECURE_RANDOM.nextBytes(secretBytes);
            StringBuilder hex = new StringBuilder(64);
            for (byte b : secretBytes) {
                hex.append(String.format(Locale.ROOT, "%02x", b));
            }
            final String sessionSecret = hex.toString();

            final ServerSocket server = new ServerSocket(0, 1, InetAddress.getByName("127.0.0.1"));
            server.setSoTimeout(10000);
            int localPort = server.getLocalPort();

            synchronized (proxyLock) {
                activeProxyServer = server;
            }

            final String cleanIp = ip.trim();
            HTTP_EXECUTOR.execute(() -> runDesktopBinaryProxy(server, sessionSecret, cleanIp, port, pathAndQuery));

            JSObject res = new JSObject();
            res.put("wsUrl", "ws://127.0.0.1:" + localPort + "/ws?s=" + sessionSecret);
            call.resolve(res);
        } catch (Exception ex) {
            closeDesktopProxyInternal();
            call.reject("No se pudo iniciar el túnel binario local: " + ex.getMessage());
        }
    }

    @PluginMethod
    public void stopDesktopProxy(PluginCall call) {
        closeDesktopProxyInternal();
        call.resolve(new JSObject().put("closed", true));
    }

    private void closeDesktopProxyInternal() {
        synchronized (proxyLock) {
            if (activeProxyClient != null) {
                try { activeProxyClient.close(); } catch (Exception ignored) {}
                activeProxyClient = null;
            }
            if (activeProxyUpstream != null) {
                try { activeProxyUpstream.close(); } catch (Exception ignored) {}
                activeProxyUpstream = null;
            }
            if (activeProxyServer != null) {
                try { activeProxyServer.close(); } catch (Exception ignored) {}
                activeProxyServer = null;
            }
        }
    }

    private void runDesktopBinaryProxy(
        ServerSocket server,
        String expectedSecret,
        String pcIp,
        int pcPort,
        String pathAndQuery
    ) {
        Socket client = null;
        SSLSocket upstream = null;
        try {
            client = server.accept();
            // Single-use listener: close listening socket immediately after accepting WebView
            try { server.close(); } catch (Exception ignored) {}

            client.setTcpNoDelay(true);
            client.setSoTimeout(30000);
            synchronized (proxyLock) {
                activeProxyClient = client;
            }

            BufferedInputStream clientIn = new BufferedInputStream(client.getInputStream(), 16384);
            OutputStream clientOut = client.getOutputStream();

            String reqLine = readHttpLine(clientIn);
            String expectedPath = "/ws?s=" + expectedSecret;
            if (reqLine == null || !reqLine.startsWith("GET " + expectedPath + " ")) {
                clientOut.write("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n".getBytes(StandardCharsets.US_ASCII));
                clientOut.flush();
                return;
            }

            String clientWsKey = null;
            String clientOrigin = null;
            while (true) {
                String hdr = readHttpLine(clientIn);
                if (hdr == null || hdr.isEmpty()) break;
                int colon = hdr.indexOf(':');
                if (colon > 0) {
                    String name = hdr.substring(0, colon).trim().toLowerCase(Locale.ROOT);
                    String val = hdr.substring(colon + 1).trim();
                    if ("sec-websocket-key".equals(name)) {
                        clientWsKey = val;
                    } else if ("origin".equals(name)) {
                        clientOrigin = val;
                    }
                }
            }

            if (clientWsKey == null
                || clientWsKey.isEmpty()
                || clientOrigin == null
                || !"https://localhost".equalsIgnoreCase(clientOrigin)) {
                clientOut.write("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n".getBytes(StandardCharsets.US_ASCII));
                clientOut.flush();
                return;
            }

            // Connect upstream to PC over pinned TLS 1.2/1.3
            SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getContext(), pcIp);
            upstream = (SSLSocket) sslCtx.getSocketFactory().createSocket();
            upstream.connect(new InetSocketAddress(pcIp, pcPort), 5000);
            upstream.setTcpNoDelay(true);
            upstream.setSoTimeout(30000);
            upstream.startHandshake();
            synchronized (proxyLock) {
                activeProxyUpstream = upstream;
            }

            byte[] upKeyBytes = new byte[16];
            SECURE_RANDOM.nextBytes(upKeyBytes);
            String upWsKey = Base64.encodeToString(upKeyBytes, Base64.NO_WRAP);

            OutputStream upOut = upstream.getOutputStream();
            String upHandshake =
                "GET " + pathAndQuery + " HTTP/1.1\r\n" +
                "Host: " + pcIp + ":" + pcPort + "\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Origin: https://localhost\r\n" +
                "Sec-WebSocket-Key: " + upWsKey + "\r\n" +
                "Sec-WebSocket-Version: 13\r\n\r\n";
            upOut.write(upHandshake.getBytes(StandardCharsets.US_ASCII));
            upOut.flush();

            BufferedInputStream upIn = new BufferedInputStream(upstream.getInputStream(), 65536);
            String upStatus = readHttpLine(upIn);
            if (upStatus == null || !upStatus.contains("101")) {
                clientOut.write("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n".getBytes(StandardCharsets.US_ASCII));
                clientOut.flush();
                return;
            }
            while (true) {
                String hdr = readHttpLine(upIn);
                if (hdr == null || hdr.isEmpty()) break;
            }

            // Complete WebSocket handshake with WebView (no compression extensions)
            MessageDigest sha1 = MessageDigest.getInstance("SHA-1");
            byte[] acceptDigest = sha1.digest((clientWsKey + WS_MAGIC_GUID).getBytes(StandardCharsets.US_ASCII));
            String acceptKey = Base64.encodeToString(acceptDigest, Base64.NO_WRAP);
            String clientResp =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n";
            clientOut.write(clientResp.getBytes(StandardCharsets.US_ASCII));
            clientOut.flush();

            // Zero-copy bidirectional binary relay
            final Socket fClient = client;
            final SSLSocket fUpstream = upstream;
            Thread c2u = new Thread(() -> {
                try {
                    byte[] buf = new byte[16384];
                    int n;
                    while ((n = clientIn.read(buf)) != -1) {
                        upOut.write(buf, 0, n);
                        upOut.flush();
                    }
                } catch (Exception ignored) {
                } finally {
                    try { fUpstream.close(); } catch (Exception ignored) {}
                }
            }, "PCRemote-WS-C2U");
            c2u.start();

            byte[] frameBuf = new byte[65536];
            int n;
            while ((n = upIn.read(frameBuf)) != -1) {
                clientOut.write(frameBuf, 0, n);
                clientOut.flush();
            }

            try { fClient.close(); } catch (Exception ignored) {}
            c2u.join(1000);
        } catch (Exception ignored) {
        } finally {
            if (client != null) {
                try { client.close(); } catch (Exception ignored) {}
            }
            if (upstream != null) {
                try { upstream.close(); } catch (Exception ignored) {}
            }
            try { server.close(); } catch (Exception ignored) {}
            synchronized (proxyLock) {
                if (activeProxyClient == client) activeProxyClient = null;
                if (activeProxyUpstream == upstream) activeProxyUpstream = null;
                if (activeProxyServer == server) activeProxyServer = null;
            }
        }
    }

    @Override
    protected void handleOnDestroy() {
        closeActiveWsInternal();
        closeDesktopProxyInternal();
        super.handleOnDestroy();
    }
}
