package com.pcremote.product;

import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.cert.X509Certificate;
import java.util.HashMap;
import java.util.Iterator;
import java.util.Map;
import java.util.concurrent.atomic.AtomicReference;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;
import org.json.JSONObject;

@CapacitorPlugin(name = "TlsTrust")
public class TlsTrustPlugin extends Plugin {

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

        final String validNonce = nonce;
        new Thread(() -> {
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
                URL url = new URL("https://" + ip.trim() + ":" + port + discoverPath);
                conn = (HttpsURLConnection) url.openConnection();
                conn.setSSLSocketFactory(sslCtx.getSocketFactory());
                conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
                conn.setConnectTimeout(1400);
                conn.setReadTimeout(1600);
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
                    PinnedCertStore.pinHost(getContext(), ip, fp);
                }

                JSObject res = new JSObject();
                res.put("found", true);
                res.put("hostname", json.optString("hostname", ip));
                res.put("ip", json.optString("ip", ip));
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
        }).start();
    }
}
