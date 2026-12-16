package com.pcremote.product;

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
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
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
    private static final int MAX_TRANSFER_BYTES = 26 * 1024 * 1024; // 25 MB + multipart overhead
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
                if (fileBytes.length > MAX_TRANSFER_BYTES) {
                    call.reject("El archivo excede el tamaño máximo permitido.");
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

                byte[] fileBytes = readStreamBounded(conn.getInputStream(), MAX_TRANSFER_BYTES);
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

    @Override
    protected void handleOnDestroy() {
        closeActiveWsInternal();
        super.handleOnDestroy();
    }
}
