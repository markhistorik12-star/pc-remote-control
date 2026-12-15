package com.pcremote.product;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.util.Map;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * Hardware-backed Android Keystore (AES-256-GCM) credential vault for PC Remote Hub.
 * Stores sensitive profile secrets (Bearer tokens and DHCP HMAC proofKeys) outside WebView localStorage.
 */
@CapacitorPlugin(name = "SecureStorage")
public class SecureStoragePlugin extends Plugin {
    private static final String ANDROID_KEYSTORE = "AndroidKeyStore";
    private static final String KEY_ALIAS = "pcremote_secure_vault_v1";
    private static final String PREFS_NAME = "pcremote_secure_vault_prefs";
    private static final String AES_GCM_TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int GCM_TAG_BITS = 128;
    private static final Object LOCK = new Object();

    private static boolean isValidKey(String key) {
        return key != null && !key.isEmpty() && key.length() <= 128 && key.matches("^[A-Za-z0-9._:-]+$");
    }

    private SecretKey getOrCreateSecretKey() throws Exception {
        KeyStore keyStore = KeyStore.getInstance(ANDROID_KEYSTORE);
        keyStore.load(null);
        if (keyStore.containsAlias(KEY_ALIAS)) {
            KeyStore.Entry entry = keyStore.getEntry(KEY_ALIAS, null);
            if (entry instanceof KeyStore.SecretKeyEntry) {
                return ((KeyStore.SecretKeyEntry) entry).getSecretKey();
            }
        }

        KeyGenerator keyGenerator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE);
        KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
            KEY_ALIAS,
            KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT
        )
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .setRandomizedEncryptionRequired(true)
            .build();
        keyGenerator.init(spec);
        return keyGenerator.generateKey();
    }

    private String encrypt(String plaintext) throws Exception {
        SecretKey key = getOrCreateSecretKey();
        Cipher cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION);
        cipher.init(Cipher.ENCRYPT_MODE, key);
        byte[] iv = cipher.getIV();
        byte[] ciphertext = cipher.doFinal(plaintext.getBytes(StandardCharsets.UTF_8));
        return Base64.encodeToString(iv, Base64.NO_WRAP) + ":" + Base64.encodeToString(ciphertext, Base64.NO_WRAP);
    }

    private String decrypt(String encoded) throws Exception {
        int sep = encoded.indexOf(':');
        if (sep <= 0 || sep >= encoded.length() - 1) {
            throw new IllegalArgumentException("Malformed vault payload");
        }
        byte[] iv = Base64.decode(encoded.substring(0, sep), Base64.NO_WRAP);
        byte[] ciphertext = Base64.decode(encoded.substring(sep + 1), Base64.NO_WRAP);
        SecretKey key = getOrCreateSecretKey();
        Cipher cipher = Cipher.getInstance(AES_GCM_TRANSFORMATION);
        cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, iv));
        byte[] plaintext = cipher.doFinal(ciphertext);
        return new String(plaintext, StandardCharsets.UTF_8);
    }

    private SharedPreferences getPrefs() {
        return getContext().getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
    }

    @PluginMethod
    public void getAll(PluginCall call) {
        synchronized (LOCK) {
            try {
                SharedPreferences prefs = getPrefs();
                Map<String, ?> all = prefs.getAll();
                JSObject entries = new JSObject();
                for (Map.Entry<String, ?> item : all.entrySet()) {
                    Object raw = item.getValue();
                    if (raw instanceof String) {
                        try {
                            entries.put(item.getKey(), decrypt((String) raw));
                        } catch (Exception ignored) {
                            // Ignore corrupted/unreadable entry rather than crashing vault load
                        }
                    }
                }
                call.resolve(new JSObject().put("entries", entries));
            } catch (Exception ex) {
                call.reject("Failed to read SecureStorage: " + ex.getMessage());
            }
        }
    }

    @PluginMethod
    public void set(PluginCall call) {
        String key = call.getString("key");
        String value = call.getString("value");
        if (!isValidKey(key) || value == null) {
            call.reject("Invalid SecureStorage key or value.");
            return;
        }
        synchronized (LOCK) {
            try {
                String encrypted = encrypt(value);
                getPrefs().edit().putString(key, encrypted).apply();
                call.resolve(new JSObject().put("saved", true));
            } catch (Exception ex) {
                call.reject("Failed to encrypt SecureStorage entry: " + ex.getMessage());
            }
        }
    }

    @PluginMethod
    public void remove(PluginCall call) {
        String key = call.getString("key");
        if (!isValidKey(key)) {
            call.reject("Invalid SecureStorage key.");
            return;
        }
        synchronized (LOCK) {
            getPrefs().edit().remove(key).apply();
            call.resolve(new JSObject().put("removed", true));
        }
    }

    @PluginMethod
    public void clear(PluginCall call) {
        synchronized (LOCK) {
            getPrefs().edit().clear().apply();
            call.resolve(new JSObject().put("cleared", true));
        }
    }
}
