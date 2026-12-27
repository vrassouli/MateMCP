(() => {
    const storageKey = "matemcp.native-enrollment";
    const fragment = new URLSearchParams(window.location.hash.slice(1));
    const fragmentRequest = fragment.get("request");
    const fragmentState = fragment.get("state");

    if (fragmentRequest && fragmentState) {
        sessionStorage.setItem(storageKey, JSON.stringify({ requestId: fragmentRequest, state: fragmentState }));
        window.history.replaceState(null, "", window.location.pathname + window.location.search);
    }

    const message = document.getElementById("native-message");
    const details = document.getElementById("native-details");
    const account = document.getElementById("native-account");
    const device = document.getElementById("native-device");
    const error = document.getElementById("native-error");
    const continueButton = document.getElementById("native-continue");
    const switchButton = document.getElementById("native-switch");

    let pending;
    let requestToken;
    let timer;
    let busy = false;

    function showError(text) {
        if (timer) window.clearInterval(timer);
        error.textContent = text;
        error.hidden = false;
        message.textContent = "Device sign-in could not continue.";
        continueButton.disabled = false;
        switchButton.disabled = false;
    }

    async function getRequestToken() {
        const response = await fetch("/api/enrollment/native/csrf", {
            method: "GET",
            credentials: "same-origin",
            cache: "no-store"
        });
        if (!response.ok) throw new Error("Could not initialize secure sign-in. Reload this page and try again.");
        const payload = await response.json();
        if (!payload.requestToken) throw new Error("Secure sign-in could not be initialized.");
        return payload.requestToken;
    }

    async function postJson(path, payload) {
        return fetch(path, {
            method: "POST",
            credentials: "same-origin",
            cache: "no-store",
            headers: {
                "Content-Type": "application/json",
                "RequestVerificationToken": requestToken
            },
            body: JSON.stringify(payload)
        });
    }

    function returnToLogin(forceAccountSelection = false) {
        const query = new URLSearchParams({ returnUrl: "/native/authorize" });
        if (forceAccountSelection) query.set("prompt", "select_account");
        window.location.replace("/login?" + query.toString());
    }

    async function connectDevice() {
        if (busy) return;
        busy = true;
        if (timer) window.clearInterval(timer);
        continueButton.disabled = true;
        switchButton.disabled = true;
        message.textContent = "Authorizing this computer…";
        try {
            const response = await postJson("/api/enrollment/native/authorize", pending);
            if (response.status === 401) {
                returnToLogin();
                return;
            }
            if (!response.ok) {
                const payload = await response.json().catch(() => ({}));
                if (response.status === 409 || payload.error === "enrollment_expired_or_invalid") {
                    showError("This sign-in request has expired or was already used. Return to MateMCP Companion and start sign-in again.");
                } else {
                    showError("MateMCP could not authorize this computer. Return to Companion and retry sign-in.");
                }
                return;
            }

            const result = await response.json();
            const callback = new URL(result.callbackUri);
            if (callback.protocol !== "http:" || callback.hostname !== "127.0.0.1" ||
                callback.pathname !== "/devices/enrollment/callback" || callback.search || callback.hash ||
                !callback.port) {
                showError("The local callback address was invalid. Return to Companion and retry sign-in.");
                return;
            }

            sessionStorage.removeItem(storageKey);
            const form = document.createElement("form");
            form.method = "post";
            form.action = callback.href;
            for (const [name, value] of [["code", result.code], ["state", result.state]]) {
                const input = document.createElement("input");
                input.type = "hidden";
                input.name = name;
                input.value = value;
                form.appendChild(input);
            }
            document.body.appendChild(form);
            message.textContent = "Returning to MateMCP Companion to finish setup…";
            form.submit();
        } catch {
            showError("A network error interrupted sign-in. Return to MateMCP Companion and retry.");
        }
    }

    async function switchAccount() {
        if (busy) return;
        busy = true;
        if (timer) window.clearInterval(timer);
        continueButton.disabled = true;
        switchButton.disabled = true;
        message.textContent = "Signing out so you can choose another account…";
        try {
            const response = await fetch("/logout?returnUrl=%2Fnative%2Fauthorize", {
                method: "POST",
                credentials: "same-origin",
                cache: "no-store",
                headers: { "RequestVerificationToken": requestToken }
            });
            if (!response.ok) throw new Error("Sign-out failed.");
            returnToLogin(true);
        } catch {
            showError("Could not switch accounts. Sign out from the MateMCP website and retry.");
        }
    }

    async function initialize() {
        try {
            const stored = sessionStorage.getItem(storageKey);
            pending = stored ? JSON.parse(stored) : null;
            if (!pending || !pending.requestId || !pending.state) {
                showError("This sign-in link is incomplete. Start sign-in from MateMCP Companion.");
                return;
            }

            requestToken = await getRequestToken();
            continueButton.addEventListener("click", connectDevice);
            switchButton.addEventListener("click", switchAccount);
            const response = await postJson("/api/enrollment/native/preview", pending);
            if (response.status === 401) {
                returnToLogin();
                return;
            }
            if (response.status === 403) {
                details.hidden = false;
                account.textContent = "Account or device mismatch";
                device.textContent = "This computer is linked to another account or is no longer available.";
                continueButton.hidden = true;
                message.textContent = "Sign in with the account that originally connected this computer, or switch accounts below. If the device was removed, sign out in Companion first.";
                return;
            }
            if (!response.ok) {
                showError("This device sign-in request is invalid or has expired.");
                return;
            }

            const preview = await response.json();
            account.textContent = preview.accountEmail;
            device.textContent = preview.deviceName;
            details.hidden = false;
            message.textContent = "Signed in successfully. This computer will connect to the account shown below.";
            continueButton.addEventListener("click", connectDevice);
            switchButton.addEventListener("click", switchAccount);

            let remaining = 6;
            message.textContent = `Signed in as ${preview.accountEmail}. Connecting this computer in ${remaining} seconds…`;
            timer = window.setInterval(() => {
                remaining -= 1;
                if (remaining <= 0) {
                    window.clearInterval(timer);
                    connectDevice();
                    return;
                }
                message.textContent = `Signed in as ${preview.accountEmail}. Connecting this computer in ${remaining} seconds…`;
            }, 1000);
        } catch {
            showError("Could not verify the sign-in request. Return to MateMCP Companion and retry.");
        }
    }

    initialize();
})();
