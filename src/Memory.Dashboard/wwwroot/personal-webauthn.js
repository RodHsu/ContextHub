const prompts = new Map();

export function supportsRegistration() {
    return window.isSecureContext &&
        typeof PublicKeyCredential === 'function' &&
        typeof navigator.credentials?.create === 'function';
}

export function supportsAuthentication() {
    return window.isSecureContext &&
        typeof PublicKeyCredential === 'function' &&
        typeof navigator.credentials?.get === 'function';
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

function requestOptions(options) {
    if (!Array.isArray(options.allowCredentials) || options.allowCredentials.length === 0)
        throw new TypeError('Existing account credentials are required.');

    return parseRequestOptions(options);
}

export function discoverableRequestOptions(options) {
    if (!Array.isArray(options.allowCredentials) || options.allowCredentials.length !== 0)
        throw new TypeError('Discoverable credentials are required.');

    return parseRequestOptions(options);
}

function parseRequestOptions(options) {
    if (typeof PublicKeyCredential.parseRequestOptionsFromJSON === 'function')
        return PublicKeyCredential.parseRequestOptionsFromJSON(options);

    return {
        ...options,
        challenge: decodeBase64Url(options.challenge),
        allowCredentials: options.allowCredentials.map(credential => ({
            ...credential,
            id: decodeBase64Url(credential.id)
        }))
    };
}

export function authenticationResponse(credential) {
    if (typeof credential.toJSON === 'function') return credential.toJSON();

    const response = credential.response;
    return {
        id: credential.id,
        rawId: encodeBase64Url(credential.rawId),
        type: credential.type,
        authenticatorAttachment: credential.authenticatorAttachment,
        clientExtensionResults: credential.getClientExtensionResults(),
        response: {
            authenticatorData: encodeBase64Url(response.authenticatorData),
            clientDataJSON: encodeBase64Url(response.clientDataJSON),
            signature: encodeBase64Url(response.signature),
            userHandle: response.userHandle == null ? null : encodeBase64Url(response.userHandle)
        }
    };
}

function bindPrompt(button, receiver, ceremonyId, requestCredential, serialize, failedMethod) {
    const controller = new AbortController();
    const signal = controller.signal;

    abortPrompt(ceremonyId);
    prompts.set(ceremonyId, controller);
    button.addEventListener('click', async () => {
        button.disabled = true;
        try {
            const credential = await requestCredential(signal);
            if (signal.aborted) return;
            if (!(credential instanceof PublicKeyCredential)) {
                await receiver.invokeMethodAsync(failedMethod, ceremonyId);
                return;
            }
            await receiver.invokeMethodAsync('CompleteFromBrowserAsync', ceremonyId, serialize(credential));
        } catch {
            if (!signal.aborted) {
                await receiver.invokeMethodAsync(failedMethod, ceremonyId).catch(() => {
                    // The owning circuit may have been disposed while the dialog was open.
                });
            }
        } finally {
            if (prompts.get(ceremonyId) === controller)
                prompts.delete(ceremonyId);
        }
    }, { once: true, signal });
}

export function bindRegistration(button, options, receiver, ceremonyId) {
    const publicKey = creationOptions(options);
    bindPrompt(button, receiver, ceremonyId, signal => navigator.credentials.create({ publicKey, signal }),
        registrationResponse, 'RegistrationFailedAsync');
}

export function bindAuthentication(button, options, receiver, ceremonyId) {
    const publicKey = requestOptions(options);
    bindPrompt(button, receiver, ceremonyId, signal => navigator.credentials.get({ publicKey, signal }),
        authenticationResponse, 'AuthenticationFailedAsync');
}

export function abortRegistration(ceremonyId) {
    abortPrompt(ceremonyId);
}

export function abortPrompt(ceremonyId) {
    const controller = prompts.get(ceremonyId);
    prompts.delete(ceremonyId);
    controller?.abort();
}
