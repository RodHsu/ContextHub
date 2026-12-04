const registrations = new Map();

export function supportsRegistration() {
    return window.isSecureContext &&
        typeof PublicKeyCredential === 'function' &&
        typeof navigator.credentials?.create === 'function';
}

function decodeBase64Url(value) {
    const base64 = value.replaceAll('-', '+').replaceAll('_', '/');
    const padded = base64.padEnd(Math.ceil(base64.length / 4) * 4, '=');
    return Uint8Array.from(atob(padded), character => character.charCodeAt(0));
}

function encodeBase64Url(buffer) {
    const bytes = new Uint8Array(buffer);
    const binary = Array.from(bytes, byte => String.fromCharCode(byte)).join('');
    return btoa(binary).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/u, '');
}

function creationOptions(options) {
    if (typeof PublicKeyCredential.parseCreationOptionsFromJSON === 'function')
        return PublicKeyCredential.parseCreationOptionsFromJSON(options);

    return {
        ...options,
        challenge: decodeBase64Url(options.challenge),
        user: { ...options.user, id: decodeBase64Url(options.user.id) },
        excludeCredentials: (options.excludeCredentials ?? []).map(credential => ({
            ...credential,
            id: decodeBase64Url(credential.id)
        }))
    };
}

function registrationResponse(credential) {
    if (typeof credential.toJSON === 'function') return credential.toJSON();

    const response = credential.response;
    return {
        id: credential.id,
        rawId: encodeBase64Url(credential.rawId),
        type: credential.type,
        authenticatorAttachment: credential.authenticatorAttachment,
        clientExtensionResults: credential.getClientExtensionResults(),
        response: {
            attestationObject: encodeBase64Url(response.attestationObject),
            clientDataJSON: encodeBase64Url(response.clientDataJSON),
            transports: response.getTransports?.() ?? []
        }
    };
}

export function bindRegistration(button, options, receiver, ceremonyId) {
    const controller = new AbortController();
    const signal = controller.signal;
    const publicKey = creationOptions(options);

    abortRegistration(ceremonyId);
    registrations.set(ceremonyId, controller);
    button.addEventListener('click', async () => {
        button.disabled = true;
        try {
            const credential = await navigator.credentials.create({ publicKey, signal });
            if (signal.aborted) return;
            if (!(credential instanceof PublicKeyCredential)) {
                await receiver.invokeMethodAsync('RegistrationFailedAsync', ceremonyId);
                return;
            }
            await receiver.invokeMethodAsync('CompleteFromBrowserAsync', ceremonyId, registrationResponse(credential));
        } catch {
            if (!signal.aborted) {
                await receiver.invokeMethodAsync('RegistrationFailedAsync', ceremonyId).catch(() => {
                    // The owning circuit may have been disposed while the dialog was open.
                });
            }
        } finally {
            if (registrations.get(ceremonyId) === controller)
                registrations.delete(ceremonyId);
        }
    }, { once: true, signal });
}

export function abortRegistration(ceremonyId) {
    const controller = registrations.get(ceremonyId);
    registrations.delete(ceremonyId);
    controller?.abort();
}
