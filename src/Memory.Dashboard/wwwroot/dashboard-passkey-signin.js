import { authenticationResponse, discoverableRequestOptions, supportsAuthentication } from './personal-webauthn.js';

const passkeyRegion = document.querySelector('[data-passkey-login]');
if (passkeyRegion && supportsAuthentication()) {
    initializePasskeySignIn(passkeyRegion);
}

function initializePasskeySignIn(region) {
    const form = region.closest('form');
    const token = form?.elements.namedItem('__RequestVerificationToken')?.value;
    const returnUrl = form?.elements.namedItem('ReturnUrl')?.value || '/';
    const passwordSubmit = form?.querySelector('button[type="submit"]');
    const passkeyButton = region.querySelector('[data-passkey-login-button]');
    const status = region.querySelector('[data-passkey-login-status]');
    if (!token || !passwordSubmit || !passkeyButton || !status) return;

    let attempt = null;
    let submittingPassword = false;
    region.hidden = false;

    form.addEventListener('submit', event => {
        if (attempt?.completing) {
            // The response may already be setting the login cookie.
            event.preventDefault();
            return;
        }

        submittingPassword = true;
        passkeyButton.disabled = true;
        attempt?.controller.abort();
    });

    window.addEventListener('pagehide', () => attempt?.controller.abort());
    window.addEventListener('pageshow', event => {
        if (!event.persisted) return;

        attempt = null;
        submittingPassword = false;
        passkeyButton.disabled = false;
        passwordSubmit.disabled = false;
        status.textContent = '';
    });

    passkeyButton.addEventListener('click', async () => {
        if (attempt || submittingPassword) return;

        const current = { controller: new AbortController(), completing: false, navigating: false };
        const { signal } = current.controller;
        attempt = current;
        passkeyButton.disabled = true;
        status.textContent = region.dataset.messageOpening;

        try {
            const { ceremonyId, options, expiresAt } = await postJson('/account/login/passkey/options', { returnUrl }, token, signal);
            const expiry = Date.parse(expiresAt);
            if (!ceremonyId || !Number.isFinite(expiry) || expiry <= Date.now()) throw new Error();
            if (signal.aborted) return;

            const credential = await navigator.credentials.get({ publicKey: discoverableRequestOptions(options), signal });
            if (signal.aborted) return;
            if (!(credential instanceof PublicKeyCredential) || expiry <= Date.now()) throw new Error();

            current.completing = true;
            passwordSubmit.disabled = true;
            status.textContent = region.dataset.messageCompleting;
            const result = await postJson('/account/login/passkey/complete', {
                ceremonyId,
                credential: authenticationResponse(credential)
            }, token, signal);
            if (signal.aborted) return;

            const destination = localDestination(result.returnUrl);
            window.location.replace(destination.href);
            current.navigating = true;
        } catch {
            if (!signal.aborted) status.textContent = region.dataset.messageFailed;
        } finally {
            if (attempt === current && !current.navigating) {
                attempt = null;
                passkeyButton.disabled = submittingPassword;
                passwordSubmit.disabled = false;
            }
        }
    });
}

async function postJson(path, body, token, signal) {
    const response = await fetch(path, {
        method: 'POST',
        credentials: 'same-origin',
        redirect: 'error',
        cache: 'no-store',
        signal,
        headers: { 'Content-Type': 'application/json', RequestVerificationToken: token },
        body: JSON.stringify(body)
    });
    if (!response.ok) throw new Error();
    return response.json();
}

function localDestination(returnUrl) {
    if (typeof returnUrl !== 'string' || !returnUrl.startsWith('/') || returnUrl.startsWith('//') || returnUrl.includes('\\'))
        throw new Error();

    const destination = new URL(returnUrl, window.location.origin);
    if (destination.origin !== window.location.origin) throw new Error();
    return destination;
}
