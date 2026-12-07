window.contextHubWorkItemRecovery = {
    read(key) {
        return sessionStorage.getItem(key);
    },
    reserve(key, ciphertext) {
        const current = sessionStorage.getItem(key);
        if (current !== null) return current;
        sessionStorage.setItem(key, ciphertext);
        return null;
    },
    clearIfMatching(key, ciphertext) {
        if (sessionStorage.getItem(key) !== ciphertext) return false;
        sessionStorage.removeItem(key);
        return true;
    }
};
