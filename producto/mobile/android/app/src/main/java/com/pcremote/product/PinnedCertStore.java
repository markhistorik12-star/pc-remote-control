package com.pcremote.product;

import android.content.Context;
import android.content.SharedPreferences;
import android.net.Uri;
import android.net.http.SslCertificate;
import android.net.http.SslError;
import android.os.Build;
import android.os.Bundle;
import java.io.ByteArrayInputStream;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.regex.Pattern;
import javax.net.ssl.SSLContext;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

public final class PinnedCertStore {
    private static final String PREFS_NAME = "pcremote_tls_pins_v1";
    private static final Pattern HEX64 = Pattern.compile("^[0-9A-F]{64}$");
    private static final long TRANSIENT_PIN_GRACE_MS = 15_000L;
    private static final ConcurrentHashMap<String, String> MEMORY_PINS = new ConcurrentHashMap<>();
    private static final ConcurrentHashMap<String, Long> RECENT_PIN_TIMESTAMPS = new ConcurrentHashMap<>();
    private static volatile boolean loaded = false;

    private PinnedCertStore() {}

    public static void ensureLoaded(Context ctx) {
        if (loaded || ctx == null) return;
        synchronized (MEMORY_PINS) {
            if (loaded) return;
            SharedPreferences prefs = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
            for (Map.Entry<String, ?> entry : prefs.getAll().entrySet()) {
                if (entry.getValue() instanceof String fp) {
                    String normalized = normalizeFingerprint(fp);
                    if (normalized != null && isPrivateLanHost(entry.getKey())) {
                        MEMORY_PINS.put(entry.getKey().toLowerCase(Locale.ROOT), normalized);
                    }
                }
            }
            loaded = true;
        }
    }

    public static String normalizeFingerprint(String raw) {
        if (raw == null) return null;
        String clean = raw.replace(":", "").trim().toUpperCase(Locale.ROOT);
        return HEX64.matcher(clean).matches() ? clean : null;
    }

    public static boolean isPrivateLanHost(String rawHost) {
        if (rawHost == null) return false;
        String host = rawHost.trim().toLowerCase(Locale.ROOT);
        if (host.equals("localhost") || host.equals("127.0.0.1")) return true;

        String[] parts = host.split("\\.");
        if (parts.length != 4) return false;
        int[] octets = new int[4];
        for (int i = 0; i < 4; i++) {
            try {
                int v = Integer.parseInt(parts[i]);
                if (v < 0 || v > 255) return false;
                octets[i] = v;
            } catch (NumberFormatException e) {
                return false;
            }
        }

        if (octets[0] == 10) return true;
        if (octets[0] == 192 && octets[1] == 168) return true;
        return octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31;
    }

    public static void pinHost(Context ctx, String host, String fingerprint) {
        ensureLoaded(ctx);
        String cleanHost = host != null ? host.trim().toLowerCase(Locale.ROOT) : "";
        String cleanFp = normalizeFingerprint(fingerprint);
        if (!isPrivateLanHost(cleanHost) || cleanFp == null) return;

        MEMORY_PINS.put(cleanHost, cleanFp);
        RECENT_PIN_TIMESTAMPS.put(cleanHost, System.currentTimeMillis());
        SharedPreferences prefs = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        prefs.edit().putString(cleanHost, cleanFp).apply();
    }

    public static void replaceAllPins(Context ctx, Map<String, String> pins) {
        ensureLoaded(ctx);
        long now = System.currentTimeMillis();
        Map<String, String> recentInFlight = new java.util.HashMap<>();
        for (Map.Entry<String, Long> tsEntry : RECENT_PIN_TIMESTAMPS.entrySet()) {
            String host = tsEntry.getKey();
            Long pinnedAt = tsEntry.getValue();
            if (pinnedAt != null && (now - pinnedAt) < TRANSIENT_PIN_GRACE_MS) {
                String existingFp = MEMORY_PINS.get(host);
                if (existingFp != null) {
                    recentInFlight.put(host, existingFp);
                }
            } else {
                RECENT_PIN_TIMESTAMPS.remove(host);
            }
        }

        SharedPreferences prefs = ctx.getApplicationContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        SharedPreferences.Editor editor = prefs.edit().clear();
        MEMORY_PINS.clear();

        if (pins != null) {
            for (Map.Entry<String, String> entry : pins.entrySet()) {
                String cleanHost = entry.getKey() != null ? entry.getKey().trim().toLowerCase(Locale.ROOT) : "";
                String cleanFp = normalizeFingerprint(entry.getValue());
                if (isPrivateLanHost(cleanHost) && cleanFp != null) {
                    MEMORY_PINS.put(cleanHost, cleanFp);
                    editor.putString(cleanHost, cleanFp);
                }
            }
        }

        // Explicit pinHost() calls from an active pairing flow (last 15s) take precedence over
        // stale React profile snapshots so re-pairing a PC after TLS cert rotation never races.
        for (Map.Entry<String, String> entry : recentInFlight.entrySet()) {
            MEMORY_PINS.put(entry.getKey(), entry.getValue());
            editor.putString(entry.getKey(), entry.getValue());
        }

        editor.apply();
    }

    public static String sha256Hex(byte[] derBytes) {
        if (derBytes == null || derBytes.length == 0) return null;
        try {
            MessageDigest md = MessageDigest.getInstance("SHA-256");
            byte[] digest = md.digest(derBytes);
            StringBuilder sb = new StringBuilder(64);
            for (byte b : digest) {
                sb.append(String.format(Locale.ROOT, "%02X", b));
            }
            return sb.toString();
        } catch (Exception e) {
            return null;
        }
    }

    private static byte[] extractCertDerBytes(SslCertificate sslCert) {
        if (sslCert == null) return null;
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                X509Certificate x509 = sslCert.getX509Certificate();
                if (x509 != null) return x509.getEncoded();
            }
            Bundle bundle = SslCertificate.saveState(sslCert);
            if (bundle != null) {
                byte[] bytes = bundle.getByteArray("x509-certificate");
                if (bytes != null && bytes.length > 0) {
                    CertificateFactory cf = CertificateFactory.getInstance("X.509");
                    X509Certificate x509 = (X509Certificate) cf.generateCertificate(new ByteArrayInputStream(bytes));
                    return x509.getEncoded();
                }
            }
        } catch (Exception ignored) {}
        return null;
    }

    public static String getPinnedFingerprint(Context ctx, String host) {
        if (ctx == null || host == null) return null;
        ensureLoaded(ctx);
        String cleanHost = host.trim().toLowerCase(Locale.ROOT);
        if (!isPrivateLanHost(cleanHost)) return null;
        return MEMORY_PINS.get(cleanHost);
    }

    public static SSLContext createPinnedSslContext(Context ctx, String host) throws Exception {
        String cleanHost = host != null ? host.trim().toLowerCase(Locale.ROOT) : "";
        if (!isPrivateLanHost(cleanHost)) {
            throw new CertificateException("Host is not a private LAN address: " + cleanHost);
        }
        String expectedFp = getPinnedFingerprint(ctx, cleanHost);
        if (expectedFp == null) {
            throw new CertificateException("No pinned TLS fingerprint registered for host: " + cleanHost);
        }

        X509TrustManager pinnedTm = new X509TrustManager() {
            @Override
            public void checkClientTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                throw new CertificateException("Client certificates not supported");
            }

            @Override
            public void checkServerTrusted(X509Certificate[] chain, String authType) throws CertificateException {
                if (chain == null || chain.length == 0 || chain[0] == null) {
                    throw new CertificateException("Server sent empty certificate chain");
                }
                String actualFp = sha256Hex(chain[0].getEncoded());
                if (actualFp == null || !MessageDigest.isEqual(
                    expectedFp.getBytes(StandardCharsets.US_ASCII),
                    actualFp.getBytes(StandardCharsets.US_ASCII)
                )) {
                    throw new CertificateException("TLS certificate SHA-256 fingerprint mismatch for " + cleanHost);
                }
            }

            @Override
            public X509Certificate[] getAcceptedIssuers() {
                return new X509Certificate[0];
            }
        };

        SSLContext sslCtx = SSLContext.getInstance("TLS");
        sslCtx.init(null, new TrustManager[] { pinnedTm }, null);
        return sslCtx;
    }

    public static boolean isTrustedPinnedError(Context ctx, SslError error) {
        if (ctx == null || error == null) return false;
        ensureLoaded(ctx);

        String urlStr = error.getUrl();
        if (urlStr == null) return false;
        Uri uri = Uri.parse(urlStr);
        String host = uri.getHost();
        if (host == null) return false;
        String cleanHost = host.trim().toLowerCase(Locale.ROOT);
        if (!isPrivateLanHost(cleanHost)) return false;

        String expectedFp = MEMORY_PINS.get(cleanHost);
        if (expectedFp == null) return false;

        byte[] der = extractCertDerBytes(error.getCertificate());
        String actualFp = sha256Hex(der);
        if (actualFp == null) return false;

        return MessageDigest.isEqual(
            expectedFp.getBytes(java.nio.charset.StandardCharsets.US_ASCII),
            actualFp.getBytes(java.nio.charset.StandardCharsets.US_ASCII)
        );
    }
}
