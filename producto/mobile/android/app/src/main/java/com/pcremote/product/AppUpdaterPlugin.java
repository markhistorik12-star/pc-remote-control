package com.pcremote.product;

import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import androidx.core.content.FileProvider;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Locale;

@CapacitorPlugin(name = "AppUpdater")
public class AppUpdaterPlugin extends Plugin {

    private static final long MAX_APK_BYTES = 150L * 1024L * 1024L; // 150 MB hard cap
    private static final int MAX_MANIFEST_BYTES = 65536; // 64 KB hard cap for SHA256SUMS.txt

    private static boolean isAllowedUpdateUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.trim().isEmpty()) return false;
        try {
            URL parsed = new URL(rawUrl.trim());
            if (!"https".equalsIgnoreCase(parsed.getProtocol())) return false;
            String host = parsed.getHost().toLowerCase();
            if ("github.com".equals(host)) {
                return parsed.getPath().toLowerCase().startsWith("/markhistorik12-star/pc-remote-control/releases/download/");
            }
            return host.equals("objects.githubusercontent.com")
                || host.equals("release-assets.githubusercontent.com");
        } catch (Exception e) {
            return false;
        }
    }

    private static boolean hasValidApkMagicBytes(File apkFile) {
        if (apkFile == null || !apkFile.exists() || apkFile.length() < 4096) return false;
        try (FileInputStream fis = new FileInputStream(apkFile)) {
            byte[] header = new byte[4];
            int n = fis.read(header);
            return n == 4
                && header[0] == 0x50 // 'P'
                && header[1] == 0x4B // 'K'
                && header[2] == 0x03
                && header[3] == 0x04;
        } catch (Exception e) {
            return false;
        }
    }

    @PluginMethod
    public void fetchChecksums(PluginCall call) {
        String manifestUrl = call.getString("url");
        if (!isAllowedUpdateUrl(manifestUrl)) {
            call.reject("URL de manifiesto SHA-256 no permitida.");
            return;
        }

        new Thread(() -> {
            HttpURLConnection conn = null;
            try {
                String currentUrl = manifestUrl.trim();
                for (int redirect = 0; redirect < 6; redirect++) {
                    if (!isAllowedUpdateUrl(currentUrl)) {
                        call.reject("Redirección de manifiesto no permitida.");
                        return;
                    }
                    conn = (HttpURLConnection) new URL(currentUrl).openConnection();
                    conn.setInstanceFollowRedirects(false);
                    conn.setConnectTimeout(10000);
                    conn.setReadTimeout(10000);
                    conn.setRequestProperty("User-Agent", "PCRemoteHub-Android");
                    int code = conn.getResponseCode();
                    if (code == HttpURLConnection.HTTP_MOVED_TEMP
                        || code == HttpURLConnection.HTTP_MOVED_PERM
                        || code == HttpURLConnection.HTTP_SEE_OTHER
                        || code == 307
                        || code == 308) {
                        String loc = conn.getHeaderField("Location");
                        conn.disconnect();
                        conn = null;
                        if (loc == null || loc.isEmpty()) {
                            call.reject("Redirección inválida al descargar manifiesto.");
                            return;
                        }
                        currentUrl = new URL(new URL(currentUrl), loc).toString();
                        continue;
                    }
                    break;
                }

                if (conn == null || conn.getResponseCode() < 200 || conn.getResponseCode() >= 300) {
                    call.reject("No se pudo descargar SHA256SUMS.txt.");
                    return;
                }

                try (InputStream in = conn.getInputStream()) {
                    byte[] buf = new byte[4096];
                    java.io.ByteArrayOutputStream baos = new java.io.ByteArrayOutputStream();
                    int total = 0;
                    int read;
                    while ((read = in.read(buf)) != -1) {
                        total += read;
                        if (total > MAX_MANIFEST_BYTES) {
                            call.reject("El manifiesto SHA-256 excede el tamaño permitido.");
                            return;
                        }
                        baos.write(buf, 0, read);
                    }
                    String text = new String(baos.toByteArray(), StandardCharsets.UTF_8);
                    call.resolve(new JSObject().put("text", text));
                }
            } catch (Exception ex) {
                call.reject("Error al leer SHA256SUMS.txt: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        }).start();
    }

    @PluginMethod
    public void downloadAndInstall(PluginCall call) {
        String apkUrl = call.getString("url");
        String expectedSha256Raw = call.getString("expectedSha256");
        if (!isAllowedUpdateUrl(apkUrl)) {
            call.reject("URL de actualización no permitida.");
            return;
        }
        String expectedSha256 = PinnedCertStore.normalizeFingerprint(expectedSha256Raw);
        if (expectedSha256 == null) {
            call.reject("El Release no incluye verificación SHA-256 válida. Por seguridad no se instalará el APK.");
            return;
        }

        Context ctx = getContext();
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
            && !ctx.getPackageManager().canRequestPackageInstalls()) {
            Intent permIntent = new Intent(
                Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:" + ctx.getPackageName())
            );
            permIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            ctx.startActivity(permIntent);
            call.reject("Autoriza 'Instalar apps desconocidas' para PC Remote Hub y vuelve a tocar Actualizar.");
            return;
        }

        new Thread(() -> {
            HttpURLConnection conn = null;
            File outFile = new File(ctx.getCacheDir(), "pcremote-update.apk");
            try {
                String currentUrl = apkUrl.trim();
                for (int redirect = 0; redirect < 6; redirect++) {
                    if (!isAllowedUpdateUrl(currentUrl)) {
                        call.reject("Redirección de descarga no permitida.");
                        return;
                    }
                    conn = (HttpURLConnection) new URL(currentUrl).openConnection();
                    conn.setInstanceFollowRedirects(false);
                    conn.setConnectTimeout(15000);
                    conn.setReadTimeout(30000);
                    conn.setRequestProperty("User-Agent", "PCRemoteHub-Android");
                    int code = conn.getResponseCode();
                    if (code == HttpURLConnection.HTTP_MOVED_TEMP
                        || code == HttpURLConnection.HTTP_MOVED_PERM
                        || code == HttpURLConnection.HTTP_SEE_OTHER
                        || code == 307
                        || code == 308) {
                        String loc = conn.getHeaderField("Location");
                        conn.disconnect();
                        conn = null;
                        if (loc == null || loc.isEmpty()) {
                            call.reject("Redirección inválida al descargar APK.");
                            return;
                        }
                        currentUrl = new URL(new URL(currentUrl), loc).toString();
                        continue;
                    }
                    break;
                }

                if (conn == null || conn.getResponseCode() < 200 || conn.getResponseCode() >= 300) {
                    int status = conn != null ? conn.getResponseCode() : 0;
                    call.reject("Error al descargar el APK (HTTP " + status + ").");
                    return;
                }

                long totalBytes = Build.VERSION.SDK_INT >= Build.VERSION_CODES.N
                    ? conn.getContentLengthLong()
                    : conn.getContentLength();

                if (totalBytes > MAX_APK_BYTES) {
                    call.reject("El APK supera el límite de seguridad permitido.");
                    return;
                }

                if (outFile.exists()) {
                    //noinspection ResultOfMethodCallIgnored
                    outFile.delete();
                }

                MessageDigest sha256 = MessageDigest.getInstance("SHA-256");
                try (InputStream in = conn.getInputStream();
                     FileOutputStream out = new FileOutputStream(outFile)) {
                    byte[] buffer = new byte[16384];
                    long downloaded = 0;
                    int lastPct = -1;
                    int read;
                    while ((read = in.read(buffer)) != -1) {
                        downloaded += read;
                        if (downloaded > MAX_APK_BYTES) {
                            out.close();
                            //noinspection ResultOfMethodCallIgnored
                            outFile.delete();
                            call.reject("El APK descargado excede el tamaño máximo permitido.");
                            return;
                        }
                        sha256.update(buffer, 0, read);
                        out.write(buffer, 0, read);
                        if (totalBytes > 0) {
                            int pct = (int) Math.min(100L, (downloaded * 100L) / totalBytes);
                            if (pct != lastPct) {
                                lastPct = pct;
                                JSObject evt = new JSObject();
                                evt.put("percent", pct);
                                notifyListeners("downloadProgress", evt);
                            }
                        }
                    }
                    out.flush();
                }

                if (!hasValidApkMagicBytes(outFile)) {
                    //noinspection ResultOfMethodCallIgnored
                    outFile.delete();
                    call.reject("El paquete APK descargado está corrupto o no es válido.");
                    return;
                }

                byte[] digest = sha256.digest();
                StringBuilder hex = new StringBuilder(64);
                for (byte b : digest) {
                    hex.append(String.format(Locale.ROOT, "%02X", b));
                }
                String actualSha256 = hex.toString();
                if (!MessageDigest.isEqual(
                    actualSha256.getBytes(StandardCharsets.US_ASCII),
                    expectedSha256.getBytes(StandardCharsets.US_ASCII)
                )) {
                    //noinspection ResultOfMethodCallIgnored
                    outFile.delete();
                    call.reject("La verificación de integridad SHA-256 falló. El APK descargado podría estar alterado.");
                    return;
                }

                JSObject doneEvt = new JSObject();
                doneEvt.put("percent", 100);
                notifyListeners("downloadProgress", doneEvt);

                Uri apkUri = FileProvider.getUriForFile(
                    ctx,
                    ctx.getPackageName() + ".fileprovider",
                    outFile
                );

                Intent installIntent = new Intent(Intent.ACTION_VIEW);
                installIntent.setDataAndType(apkUri, "application/vnd.android.package-archive");
                installIntent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
                installIntent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                ctx.startActivity(installIntent);

                JSObject res = new JSObject();
                res.put("started", true);
                call.resolve(res);
            } catch (Exception ex) {
                if (outFile.exists()) {
                    //noinspection ResultOfMethodCallIgnored
                    outFile.delete();
                }
                call.reject("No se pudo descargar o abrir la actualización: " + ex.getMessage());
            } finally {
                if (conn != null) {
                    conn.disconnect();
                }
            }
        }).start();
    }
}
