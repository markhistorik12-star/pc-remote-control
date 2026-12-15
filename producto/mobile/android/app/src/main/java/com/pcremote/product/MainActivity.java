package com.pcremote.product;

import android.net.Uri;
import android.net.http.SslError;
import android.os.Bundle;
import android.webkit.SslErrorHandler;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebView;
import com.getcapacitor.BridgeActivity;
import com.getcapacitor.BridgeWebViewClient;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.URL;
import java.util.HashMap;
import java.util.Map;
import javax.net.ssl.HttpsURLConnection;
import javax.net.ssl.SSLContext;

public class MainActivity extends BridgeActivity {
    @Override
    public void onCreate(Bundle savedInstanceState) {
        registerPlugin(AppUpdaterPlugin.class);
        registerPlugin(ScreenControlPlugin.class);
        registerPlugin(TlsTrustPlugin.class);
        registerPlugin(SecureStoragePlugin.class);
        super.onCreate(savedInstanceState);
        PinnedCertStore.ensureLoaded(getApplicationContext());
    }

    @Override
    public void onStart() {
        super.onStart();
        if (this.bridge != null && this.bridge.getWebView() != null) {
            this.bridge.setWebViewClient(new BridgeWebViewClient(this.bridge) {
                @Override
                public void onReceivedSslError(WebView view, SslErrorHandler handler, SslError error) {
                    if (PinnedCertStore.isTrustedPinnedError(getApplicationContext(), error)) {
                        handler.proceed();
                    } else {
                        handler.cancel();
                    }
                }

                @Override
                public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                    if (request != null && "GET".equalsIgnoreCase(request.getMethod())) {
                        Uri uri = request.getUrl();
                        if (uri != null
                            && "https".equalsIgnoreCase(uri.getScheme())
                            && uri.getHost() != null
                            && uri.getPath() != null
                            && uri.getPath().startsWith("/api/apps/icon/")
                            && PinnedCertStore.getPinnedFingerprint(getApplicationContext(), uri.getHost()) != null) {
                            WebResourceResponse proxied = fetchPinnedIcon(uri);
                            if (proxied != null) {
                                return proxied;
                            }
                        }
                    }
                    return super.shouldInterceptRequest(view, request);
                }
            });
        }
    }

    private WebResourceResponse fetchPinnedIcon(Uri uri) {
        HttpsURLConnection conn = null;
        try {
            String host = uri.getHost();
            SSLContext sslCtx = PinnedCertStore.createPinnedSslContext(getApplicationContext(), host);
            conn = (HttpsURLConnection) new URL(uri.toString()).openConnection();
            conn.setSSLSocketFactory(sslCtx.getSocketFactory());
            conn.setHostnameVerifier((hostname, session) -> PinnedCertStore.isPrivateLanHost(hostname));
            conn.setConnectTimeout(3000);
            conn.setReadTimeout(3000);
            conn.setRequestMethod("GET");

            int code = conn.getResponseCode();
            if (code >= 200 && code < 300) {
                String contentType = conn.getContentType();
                if (contentType == null || contentType.isEmpty()) {
                    contentType = "image/png";
                } else {
                    int semi = contentType.indexOf(';');
                    if (semi > 0) contentType = contentType.substring(0, semi).trim();
                }

                ByteArrayOutputStream baos = new ByteArrayOutputStream();
                try (InputStream in = conn.getInputStream()) {
                    byte[] buf = new byte[4096];
                    int n;
                    while ((n = in.read(buf)) != -1) {
                        baos.write(buf, 0, n);
                    }
                }

                Map<String, String> headers = new HashMap<>();
                headers.put("Cache-Control", "public, max-age=3600");
                headers.put("Access-Control-Allow-Origin", "https://localhost");
                return new WebResourceResponse(
                    contentType,
                    null,
                    200,
                    "OK",
                    headers,
                    new ByteArrayInputStream(baos.toByteArray())
                );
            }
        } catch (Exception ignored) {
            // Fall through to default handling
        } finally {
            if (conn != null) {
                conn.disconnect();
            }
        }
        return null;
    }
}
