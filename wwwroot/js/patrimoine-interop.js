// Patrimoine PWA Interop: IndexedDB, AES-256-GCM Vault Crypto, iCloud Drive Share/Download, Theme, Local PDF Text Fallback, WebAuthn (Face ID / Touch ID)
window.patrimoineInterop = (() => {
    const DB_NAME = 'PatrimoineLocalDB';
    const DB_VERSION = 1;
    const STORE_NAME = 'vaults';
    const VAULT_KEY = 'primary';
    const ICLOUD_DIR_KEY = 'quick_icloud_dir';
    const QUICK_PASSPHRASE_KEY = 'patrimoine_quick_sync_passphrase_v1';
    const LOCK_CONFIG_KEY = 'patrimoine_device_lock_v1';

    function openDb() {
        return new Promise((resolve, reject) => {
            const req = indexedDB.open(DB_NAME, DB_VERSION);
            req.onupgradeneeded = () => {
                const db = req.result;
                if (!db.objectStoreNames.contains(STORE_NAME)) {
                    db.createObjectStore(STORE_NAME);
                }
            };
            req.onsuccess = () => resolve(req.result);
            req.onerror = () => reject(req.error);
        });
    }

    async function loadVaultJson() {
        try {
            const db = await openDb();
            return await new Promise((resolve, reject) => {
                const tx = db.transaction(STORE_NAME, 'readonly');
                const store = tx.objectStore(STORE_NAME);
                const req = store.get(VAULT_KEY);
                req.onsuccess = () => resolve(req.result || null);
                req.onerror = () => reject(req.error);
            });
        } catch (err) {
            console.warn('IndexedDB unavailable, falling back to localStorage:', err);
            return localStorage.getItem('patrimoine_vault');
        }
    }

    async function saveVaultJson(json) {
        try {
            const db = await openDb();
            await new Promise((resolve, reject) => {
                const tx = db.transaction(STORE_NAME, 'readwrite');
                const store = tx.objectStore(STORE_NAME);
                store.put(json, VAULT_KEY);
                tx.oncomplete = () => resolve();
                tx.onerror = () => reject(tx.error);
                tx.onabort = () => reject(tx.error || new Error('IndexedDB transaction aborted'));
            });
        } catch (err) {
            console.warn('IndexedDB save failed, using localStorage:', err);
            localStorage.setItem('patrimoine_vault', json);
        }
    }

    function bytesToBase64(bytes) {
        let binary = '';
        const chunk = 0x8000;
        for (let i = 0; i < bytes.length; i += chunk) {
            binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
        }
        return btoa(binary);
    }

    function base64ToBytes(b64) {
        const binary = atob(b64);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) {
            bytes[i] = binary.charCodeAt(i);
        }
        return bytes;
    }

    async function deriveKey(password, salt) {
        const enc = new TextEncoder();
        const keyMaterial = await crypto.subtle.importKey(
            'raw',
            enc.encode(password),
            'PBKDF2',
            false,
            ['deriveKey']
        );
        return crypto.subtle.deriveKey(
            { name: 'PBKDF2', salt, iterations: 250000, hash: 'SHA-256' },
            keyMaterial,
            { name: 'AES-GCM', length: 256 },
            false,
            ['encrypt', 'decrypt']
        );
    }

    async function encryptVault(plainJson, password) {
        const salt = crypto.getRandomValues(new Uint8Array(16));
        const iv = crypto.getRandomValues(new Uint8Array(12));
        const key = await deriveKey(password, salt);
        const data = new TextEncoder().encode(plainJson);
        const encrypted = await crypto.subtle.encrypt({ name: 'AES-GCM', iv }, key, data);

        return JSON.stringify({
            format: 'patrimoine-vault-v1',
            kdf: 'PBKDF2-SHA256-250000',
            cipher: 'AES-256-GCM',
            exportedAt: new Date().toISOString(),
            salt: bytesToBase64(salt),
            iv: bytesToBase64(iv),
            ciphertext: bytesToBase64(new Uint8Array(encrypted))
        }, null, 2);
    }

    async function decryptVault(envelopeJson, password) {
        const envelope = JSON.parse(envelopeJson);
        if (envelope.format !== 'patrimoine-vault-v1') {
            throw new Error('Format de fichier coffre non reconnu.');
        }
        const salt = base64ToBytes(envelope.salt);
        const iv = base64ToBytes(envelope.iv);
        const ciphertext = base64ToBytes(envelope.ciphertext);
        const key = await deriveKey(password, salt);
        try {
            const decrypted = await crypto.subtle.decrypt({ name: 'AES-GCM', iv }, key, ciphertext);
            return new TextDecoder().decode(decrypted);
        } catch {
            throw new Error('Mot de passe incorrect ou fichier corrompu.');
        }
    }

    async function saveFileToDevice(fileName, content, preferShare = false) {
        const mime = fileName.toLowerCase().endsWith('.bin') ? 'application/octet-stream' : 'application/json';
        const blob = new Blob([content], { type: mime });
        const file = new File([blob], fileName, { type: mime });

        if (preferShare && navigator.canShare && navigator.canShare({ files: [file] })) {
            try {
                await navigator.share({
                    files: [file],
                    title: 'Coffre Patrimoine',
                    text: 'Sauvegarde chiffrée Patrimoine pour iCloud Drive'
                });
                return 'shared';
            } catch (e) {
                if (e && e.name === 'AbortError') return 'cancelled';
            }
        }

        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        return 'downloaded';
    }

    async function saveBinaryFileToDevice(fileName, base64Content, mimeType, preferShare = false) {
        const bytes = base64ToBytes(base64Content);
        const blob = new Blob([bytes], { type: mimeType });
        const file = new File([blob], fileName, { type: mimeType });

        if (preferShare && navigator.canShare && navigator.canShare({ files: [file] })) {
            try {
                await navigator.share({
                    files: [file],
                    title: fileName
                });
                return 'shared';
            } catch (e) {
                if (e && e.name === 'AbortError') return 'cancelled';
            }
        }

        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = fileName;
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        return 'downloaded';
    }

    function printWithTitle(pdfTitle) {
        const previousTitle = document.title;
        document.title = pdfTitle;
        const restore = () => {
            document.title = previousTitle;
            window.removeEventListener('afterprint', restore);
        };
        window.addEventListener('afterprint', restore);
        window.print();
        setTimeout(restore, 2000);
    }

    function applyTheme(theme) {
        const root = document.documentElement;
        if (theme === 'dark') {
            root.setAttribute('data-theme', 'dark');
            localStorage.setItem('patrimoine_theme', 'dark');
        } else if (theme === 'light') {
            root.setAttribute('data-theme', 'light');
            localStorage.setItem('patrimoine_theme', 'light');
        } else {
            root.removeAttribute('data-theme');
            localStorage.removeItem('patrimoine_theme');
        }
    }

    // --- WebAuthn Biometric Authentication (Face ID on iPhone / Touch ID on macOS) ---
    async function getBiometricCapabilities() {
        const ua = navigator.userAgent || '';
        const isIOS = /iPhone|iPad|iPod/i.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
        const isMac = /Macintosh|Mac OS X/i.test(ua) && !isIOS;

        let label = 'Biométrie';
        if (isIOS) label = 'Face ID / Touch ID';
        else if (isMac) label = 'Touch ID (macOS)';

        let available = false;
        let reason = '';

        if (!window.isSecureContext) {
            reason = 'WebAuthn requiert HTTPS (ou localhost).';
        } else if (!window.PublicKeyCredential || !navigator.credentials) {
            reason = 'WebAuthn n\'est pas supporté par ce navigateur.';
        } else {
            try {
                available = await PublicKeyCredential.isUserVerifyingPlatformAuthenticatorAvailable();
                if (!available) {
                    reason = 'Aucun capteur biométrique (Face ID / Touch ID) détecté sur cet appareil.';
                }
            } catch {
                available = false;
                reason = 'Impossible de vérifier la disponibilité biométrique.';
            }
        }

        return { available, label, isIOS, isMac, reason };
    }

    async function registerBiometricCredential() {
        if (!window.PublicKeyCredential || !navigator.credentials) {
            throw new Error('Authentification biométrique non supportée sur ce navigateur.');
        }

        const challenge = crypto.getRandomValues(new Uint8Array(32));
        const userId = crypto.getRandomValues(new Uint8Array(16));
        const rpId = window.location.hostname || 'localhost';

        const credential = await navigator.credentials.create({
            publicKey: {
                challenge,
                rp: { name: 'Patrimoine', id: rpId },
                user: {
                    id: userId,
                    name: 'proprietaire@patrimoine.local',
                    displayName: 'Coffre Patrimoine'
                },
                pubKeyCredParams: [
                    { type: 'public-key', alg: -7 },   // ES256 (Apple Secure Enclave)
                    { type: 'public-key', alg: -257 }  // RS256 fallback
                ],
                authenticatorSelection: {
                    authenticatorAttachment: 'platform',
                    userVerification: 'required',
                    residentKey: 'preferred'
                },
                timeout: 60000,
                attestation: 'none'
            }
        });

        if (!credential || !credential.rawId) {
            throw new Error('Enregistrement biométrique annulé.');
        }

        return bytesToBase64(new Uint8Array(credential.rawId));
    }

    async function verifyBiometricCredential(credentialIdBase64) {
        if (!window.PublicKeyCredential || !navigator.credentials) {
            throw new Error('Authentification biométrique non supportée.');
        }

        const challenge = crypto.getRandomValues(new Uint8Array(32));
        const credId = base64ToBytes(credentialIdBase64);
        const rpId = window.location.hostname || 'localhost';

        const assertion = await navigator.credentials.get({
            publicKey: {
                challenge,
                rpId,
                allowCredentials: [
                    {
                        type: 'public-key',
                        id: credId,
                        transports: ['internal']
                    }
                ],
                userVerification: 'required',
                timeout: 60000
            }
        });

        return !!(assertion && assertion.response);
    }

    async function hashPin(pin, saltBase64) {
        const salt = saltBase64 ? base64ToBytes(saltBase64) : crypto.getRandomValues(new Uint8Array(16));
        const enc = new TextEncoder().encode(pin);
        const combined = new Uint8Array(salt.length + enc.length);
        combined.set(salt, 0);
        combined.set(enc, salt.length);

        const digest = await crypto.subtle.digest('SHA-256', combined);
        return {
            salt: bytesToBase64(salt),
            hash: bytesToBase64(new Uint8Array(digest))
        };
    }

    function loadLockConfigJson() {
        return localStorage.getItem(LOCK_CONFIG_KEY);
    }

    function saveLockConfigJson(json) {
        if (!json) localStorage.removeItem(LOCK_CONFIG_KEY);
        else localStorage.setItem(LOCK_CONFIG_KEY, json);
    }

    let _hiddenAt = null;
    let _dotNetLockRef = null;

    function registerAutoLockWatcher(dotNetRef) {
        _dotNetLockRef = dotNetRef;
        if (window.__patrimoineVisibilityBound) return;
        window.__patrimoineVisibilityBound = true;

        document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'hidden') {
                _hiddenAt = Date.now();
            } else if (document.visibilityState === 'visible' && _hiddenAt && _dotNetLockRef) {
                const elapsedMs = Date.now() - _hiddenAt;
                _hiddenAt = null;
                _dotNetLockRef.invokeMethodAsync('OnAppResumedFromBackground', elapsedMs).catch(() => {});
            }
        });
    }

    // Lightweight offline PDF text extractor (handles uncompressed & FlateDecode streams in Safari 16.4+ / Chrome)
    async function extractBasicPdfText(base64Data) {
        try {
            const bytes = base64ToBytes(base64Data);
            const raw = new TextDecoder('latin1').decode(bytes);
            const texts = [];

            const collectText = (content) => {
                const matches = content.match(/\((?:\\.|[^\\()])*\)\s*Tj|\[(?:[^\[\]]*)\]\s*TJ/g);
                if (!matches) return;
                for (const m of matches) {
                    const parts = m.match(/\((?:\\.|[^\\()])*\)/g);
                    if (!parts) continue;
                    const line = parts.map(p =>
                        p.slice(1, -1)
                            .replace(/\\n/g, '\n')
                            .replace(/\\r/g, '')
                            .replace(/\\t/g, '\t')
                            .replace(/\\\(/g, '(')
                            .replace(/\\\)/g, ')')
                            .replace(/\\\\/g, '\\')
                    ).join('');
                    if (line.trim()) texts.push(line.trim());
                }
            };

            const streamRegex = /stream\r?\n([\s\S]*?)\r?\nendstream/g;
            let match;
            while ((match = streamRegex.exec(raw)) !== null) {
                const streamStr = match[1];
                collectText(streamStr);

                if (typeof DecompressionStream !== 'undefined' && streamStr.length > 8 && streamStr.length < 2_000_000) {
                    try {
                        const buf = new Uint8Array(streamStr.length);
                        for (let i = 0; i < streamStr.length; i++) buf[i] = streamStr.charCodeAt(i) & 0xff;
                        const ds = new DecompressionStream('deflate');
                        const writer = ds.writable.getWriter();
                        writer.write(buf);
                        writer.close();
                        const decompressed = await new Response(ds.readable).text();
                        collectText(decompressed);
                    } catch {
                        // Not a deflate stream
                    }
                }
            }

            return texts.join('\n');
        } catch (err) {
            console.warn('Local PDF text extraction failed:', err);
            return '';
        }
    }

    let _cachedDirHandle = null;

    async function getSavedDirHandle() {
        if (_cachedDirHandle) return _cachedDirHandle;
        try {
            const db = await openDb();
            const h = await new Promise((resolve, reject) => {
                const tx = db.transaction(STORE_NAME, 'readonly');
                const req = tx.objectStore(STORE_NAME).get(ICLOUD_DIR_KEY);
                req.onsuccess = () => resolve(req.result || null);
                req.onerror = () => reject(req.error);
            });
            _cachedDirHandle = h;
            return h;
        } catch {
            return null;
        }
    }

    // Preload saved folder handle at startup so 1-click import never loses browser user-gesture
    getSavedDirHandle().catch(() => {});

    async function saveDirHandle(handle) {
        _cachedDirHandle = handle || null;
        try {
            const db = await openDb();
            await new Promise((resolve, reject) => {
                const tx = db.transaction(STORE_NAME, 'readwrite');
                tx.objectStore(STORE_NAME).put(handle, ICLOUD_DIR_KEY);
                tx.oncomplete = () => resolve();
                tx.onerror = () => reject(tx.error);
            });
        } catch { /* ignore */ }
    }

    async function ensureDirPermission(handle, mode) {
        if (!handle) return false;
        const opts = { mode: mode || 'readwrite' };
        if (handle.queryPermission && (await handle.queryPermission(opts)) === 'granted') return true;
        if (handle.requestPermission && (await handle.requestPermission(opts)) === 'granted') return true;
        return false;
    }

    async function pickQuickBackupFolder() {
        if (typeof window.showDirectoryPicker !== 'function') {
            return { status: 'unsupported', name: '' };
        }
        try {
            const handle = await window.showDirectoryPicker({ id: 'patrimoine-icloud', mode: 'readwrite' });
            await saveDirHandle(handle);
            return { status: 'ok', name: handle.name || 'iCloud Drive' };
        } catch (e) {
            if (e && e.name === 'AbortError') return { status: 'cancelled', name: '' };
            return { status: 'error', name: e?.message || 'Erreur sélection dossier' };
        }
    }

    async function quickExportToICloud(fileName, content) {
        if (typeof window.showDirectoryPicker === 'function') {
            try {
                let dirHandle = await getSavedDirHandle();
                if (dirHandle) {
                    const ok = await ensureDirPermission(dirHandle, 'readwrite');
                    if (!ok) dirHandle = null;
                }
                if (!dirHandle) {
                    dirHandle = await window.showDirectoryPicker({ id: 'patrimoine-icloud', mode: 'readwrite' });
                    await saveDirHandle(dirHandle);
                }
                const fileHandle = await dirHandle.getFileHandle(fileName, { create: true });
                const writable = await fileHandle.createWritable();
                await writable.write(content);
                await writable.close();
                return 'folder:' + (dirHandle.name || 'iCloud Drive');
            } catch (e) {
                if (e && e.name === 'AbortError') return 'cancelled';
                // Fall back to Share Sheet / standard download
            }
        }
        return await saveFileToDevice(fileName, content, true);
    }

    function pickFileViaInput() {
        return new Promise((resolve) => {
            const input = document.createElement('input');
            input.type = 'file';
            input.accept = '.bin,.patrimoine,.json,application/octet-stream';
            input.style.display = 'none';
            let settled = false;
            const finish = (result) => {
                if (settled) return;
                settled = true;
                window.removeEventListener('focus', onWindowFocus);
                if (input.parentNode) input.parentNode.removeChild(input);
                resolve(result);
            };
            const onWindowFocus = () => {
                // If user cancelled the native picker without firing 'cancel', settle cleanly after focus returns
                setTimeout(() => {
                    if (!settled && (!input.files || input.files.length === 0)) {
                        finish({ status: 'cancelled', fileName: '', content: '', source: '' });
                    }
                }, 600);
            };
            input.addEventListener('change', async () => {
                const file = input.files && input.files[0];
                if (!file) { finish({ status: 'cancelled', fileName: '', content: '', source: '' }); return; }
                try {
                    const text = await file.text();
                    finish({ status: 'ok', fileName: file.name, content: text, source: 'picker' });
                } catch {
                    finish({ status: 'error', fileName: file.name, content: '', source: '' });
                }
            });
            input.addEventListener('cancel', () => {
                finish({ status: 'cancelled', fileName: '', content: '', source: '' });
            });
            document.body.appendChild(input);
            window.addEventListener('focus', onWindowFocus);
            input.click();
        });
    }

    async function pickFileViaOpenPickerOrInput() {
        if (typeof window.showOpenFilePicker === 'function') {
            try {
                const [fileHandle] = await window.showOpenFilePicker({
                    id: 'patrimoine-icloud-import',
                    multiple: false,
                    types: [{
                        description: 'Coffre chiffré Patrimoine (.bin)',
                        accept: { 'application/octet-stream': ['.bin', '.patrimoine', '.json'] }
                    }]
                });
                const file = await fileHandle.getFile();
                const text = await file.text();
                return { status: 'ok', fileName: file.name, content: text, source: 'picker' };
            } catch (e) {
                if (e && e.name === 'AbortError') return { status: 'cancelled', fileName: '', content: '', source: '' };
            }
        }
        return await pickFileViaInput();
    }

    function quickImportFromICloud() {
        // Fast synchronous path when no saved directory handle exists (preserves browser user-gesture!)
        if (!_cachedDirHandle) {
            return pickFileViaOpenPickerOrInput();
        }

        return (async () => {
            try {
                const dirHandle = _cachedDirHandle;
                if (dirHandle && (await ensureDirPermission(dirHandle, 'read'))) {
                    const patBacFiles = [];
                    const patLegacyFiles = [];
                    for await (const entry of dirHandle.values()) {
                        if (entry.kind === 'file' && entry.name.toLowerCase().endsWith('.bin')) {
                            if (entry.name.startsWith('PatBac_')) patBacFiles.push(entry);
                            else if (entry.name.startsWith('PAT')) patLegacyFiles.push(entry);
                        }
                    }
                    const candidates = patBacFiles.length > 0 ? patBacFiles : patLegacyFiles;
                    if (candidates.length > 0) {
                        candidates.sort((a, b) => b.name.localeCompare(a.name));
                        const latest = candidates[0];
                        const file = await latest.getFile();
                        const text = await file.text();
                        return { status: 'ok', fileName: latest.name, content: text, source: 'folder:' + (dirHandle.name || 'iCloud Drive') };
                    }
                }
            } catch (e) {
                if (e && e.name === 'AbortError') return { status: 'cancelled', fileName: '', content: '', source: '' };
            }
            return await pickFileViaOpenPickerOrInput();
        })();
    }

    function getQuickBackupPassphrase() {
        try {
            return localStorage.getItem(QUICK_PASSPHRASE_KEY) || '';
        } catch {
            return '';
        }
    }

    function setQuickBackupPassphrase(passphrase) {
        try {
            if (!passphrase) localStorage.removeItem(QUICK_PASSPHRASE_KEY);
            else localStorage.setItem(QUICK_PASSPHRASE_KEY, passphrase);
            return true;
        } catch {
            return false;
        }
    }

    return {
        loadVaultJson,
        saveVaultJson,
        encryptVault,
        decryptVault,
        saveFileToDevice,
        saveBinaryFileToDevice,
        pickQuickBackupFolder,
        quickExportToICloud,
        quickImportFromICloud,
        getQuickBackupPassphrase,
        setQuickBackupPassphrase,
        printWithTitle,
        applyTheme,
        extractBasicPdfText,
        getBiometricCapabilities,
        registerBiometricCredential,
        verifyBiometricCredential,
        hashPin,
        loadLockConfigJson,
        saveLockConfigJson,
        registerAutoLockWatcher
    };
})();
