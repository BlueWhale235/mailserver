const mailStyles = new Set((
    'background-color border border-top border-right border-bottom border-left border-collapse border-color border-radius ' +
    'border-spacing border-style border-width color display font font-family font-size font-style font-weight ' +
    'height letter-spacing line-height margin margin-top margin-right margin-bottom margin-left max-height max-width ' +
    'min-height min-width padding padding-top padding-right padding-bottom padding-left table-layout text-align ' +
    'text-decoration text-indent text-transform vertical-align white-space width word-break'
).split(' '));
const remoteResourceHash = '#allowRemoteResource';

function mailUrl(value) {
    if (!/^(https?:\/\/|\/\/)/i.test(value)) return null;
    const url = URL.parse(value, location.origin);
    return url && !url.username && !url.password ? url : null;
}

function allowsRemoteImages(id) {
    return location.pathname === '/mail/' + id && location.hash === remoteResourceHash;
}

class WebmailMessageBody extends HTMLElement {
    #message;
    #remoteImages;
    #observer;
    #frame;
    #notice;

    constructor() {
        super();
        const root = this.attachShadow({ mode: 'open' });
        root.innerHTML = `
            <link rel="stylesheet" href="/mail-reader.css">
            <div class="image-notice" hidden>
                <span>为保护你的隐私，已阻止此邮件中的外域图片。</span>
                <button type="button">显示本封邮件的外域图片</button>
            </div>`;
        this.#notice = root.querySelector('.image-notice');
        this.#notice.querySelector('button').addEventListener('click', () => {
            if (location.pathname !== '/mail/' + this.#message.id) return;
            history.replaceState(history.state, '', location.pathname + location.search + remoteResourceHash);
            this.#refreshPermission();
            this.#frame?.focus();
        });
    }

    set message(value) {
        if (this.#message?.id === value.id && this.#message?.htmlDocument === value.htmlDocument) return;
        this.#message = value;
        if (this.isConnected) this.#render();
    }

    connectedCallback() {
        window.addEventListener('popstate', this.#refreshPermission);
        window.addEventListener('hashchange', this.#refreshPermission);
        if (this.#message) this.#render();
    }

    disconnectedCallback() {
        window.removeEventListener('popstate', this.#refreshPermission);
        window.removeEventListener('hashchange', this.#refreshPermission);
        this.#observer?.disconnect();
        this.#frame?.remove();
    }

    #refreshPermission = () => {
        if (this.#message && allowsRemoteImages(this.#message.id) !== this.#remoteImages) this.#render();
    };

    #render() {
        this.#observer?.disconnect();
        this.#frame?.remove();
        const allowRemote = this.#remoteImages = allowsRemoteImages(this.#message.id);
        const template = document.createElement('template');
        template.innerHTML = this.#message.htmlDocument;
        const images = [];
        let blocked = false;
        for (const img of template.content.querySelectorAll('img')) {
            const value = (img.dataset.mailSrc || '').trim();
            const inline = img.dataset.mailInlineSrc && URL.parse(img.dataset.mailInlineSrc, location.origin);
            const url = inline?.origin === location.origin ? inline : mailUrl(value);
            if (url && url.origin !== location.origin && !allowRemote) {
                blocked = true;
            } else if (url || /^data:image\/(?:avif|gif|jpeg|png|webp);base64,[a-z0-9+/=\s]+$/i.test(value)) {
                images.push([img, url?.href ?? value]);
                continue;
            }
            img.replaceWith(img.alt);
        }
        this.#notice.hidden = !blocked;

        const frame = this.#frame = document.createElement('iframe');
        frame.title = 'HTML 邮件正文';
        frame.setAttribute('sandbox', 'allow-same-origin allow-popups allow-popups-to-escape-sandbox');
        frame.referrerPolicy = 'no-referrer';
        frame.src = '/mail-body.html';
        frame.addEventListener('load', () => {
            const doc = frame.contentDocument;
            if (!doc?.body || frame !== this.#frame || !this.isConnected) return;
            if (!allowRemote) {
                // The frame policy also blocks a same-origin image redirecting to another origin.
                const policy = doc.createElement('meta');
                policy.httpEquiv = 'Content-Security-Policy';
                policy.content = "img-src 'self' data:";
                doc.head.append(policy);
            }

            const css = doc.createElement('div').style;
            for (const element of template.content.querySelectorAll('[data-mail-style]')) {
                css.cssText = element.dataset.mailStyle;
                for (const property of css) {
                    if (mailStyles.has(property)) element.style.setProperty(property, css.getPropertyValue(property), css.getPropertyPriority(property));
                }
            }
            for (const link of template.content.querySelectorAll('a[data-mail-href]')) {
                const value = link.dataset.mailHref.trim();
                const url = mailUrl(value);
                if (!url && !/^mailto:/i.test(value)) continue;
                link.href = url?.href ?? value;
                link.target = '_blank';
                link.rel = 'noopener noreferrer';
            }
            doc.body.replaceChildren(template.content);
            for (const [img, src] of images) {
                img.referrerPolicy = 'no-referrer';
                img.src = src;
            }
            this.#observer = new ResizeObserver(() => {
                frame.height = Math.max(32, doc.body.offsetHeight, doc.body.scrollHeight);
            });
            this.#observer.observe(doc.body);
        }, { once: true });
        this.shadowRoot.append(frame);
    }
}

customElements.define('webmail-message-body', WebmailMessageBody);
