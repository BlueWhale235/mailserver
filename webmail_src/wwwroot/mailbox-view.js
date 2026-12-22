import { useActions } from './actions.js';
import { h, reactive } from './vendor/vue.runtime-3.5.42.js';
import './mail-reader.js';

export function mailLink(url, className, children, attributes = {}) {
    return h('a', { href: url, class: className, 'data-mail-link': '', ...attributes }, children);
}

function icon(name, className = '') {
    return h('svg', { class: ['icon', className], 'aria-hidden': 'true' }, [
        h('use', { href: `/webmail-icons.svg#${name}` })
    ]);
}

export function brand(name = 'MailServer', link = false) {
    const content = [h('span', { class: 'brand-icon', 'aria-hidden': 'true' }), h('span', { class: 'brand-label' }, name)];
    return link ? mailLink('/mail', 'brand', content, { 'aria-label': 'MailServer 邮箱' }) : h('div', { class: 'brand' }, content);
}

const segmenter = typeof Intl.Segmenter === 'function' ? new Intl.Segmenter('zh-CN') : null;
function avatar(sender, className, unread = false) {
    const initial = (segmenter?.segment(sender)[Symbol.iterator]().next().value?.segment ?? [...sender][0] ?? '?').toUpperCase();
    return h('span', { class: ['avatar', className], 'data-tone': initial.charCodeAt(0) % 5, 'aria-hidden': 'true' },
        [initial, unread ? h('span', { class: 'message-indicator' }) : null]);
}

function foldersView(mailbox, signingOut, signOut, actions) {
    const management = new Set(['archive', 'junk', 'trash']);
    const groups = [
        ['文件夹', mailbox.folders.filter(folder => !management.has(folder.icon))],
        ['管理', mailbox.folders.filter(folder => management.has(folder.icon))]
    ];
    return h('aside', { class: 'sidebar', id: 'mail-sidebar' }, [
        h('header', { class: 'sidebar-header' }, [
            brand('MailServer', true),
            h('div', { class: 'account' }, h('span', { class: 'account-address', title: mailbox.address }, mailbox.address))
        ]),
        actions.quick(),
        h('nav', { class: 'folders', 'aria-label': '邮件文件夹' }, groups.filter(([, items]) => items.length).map(([name, items]) =>
            h('div', { class: 'folder-group', key: name }, [
                h('h2', name),
                ...items.map(folder => {
                    const selected = folder.id === mailbox.selectedFolder;
                    return mailLink(folder.url, ['folder', { selected }], [
                        icon(folder.icon, 'folder-icon'),
                        h('span', { class: 'folder-name' }, folder.name),
                        folder.unreadCount > 0
                            ? h('span', { class: 'unread-count', 'aria-label': `${folder.unreadCount} 封未读` }, folder.unreadCount)
                            : null
                    ], { key: folder.id, title: folder.name, 'aria-current': selected ? 'page' : null });
                })
            ])
        )),
        h('form', { class: 'signout', onSubmit: event => { event.preventDefault(); signOut(); } }, [
            h('button', { class: 'button quiet', type: 'submit', disabled: signingOut, 'aria-label': '退出登录', title: '退出登录' },
                [icon('signout'), h('span', { class: 'signout-label' }, '退出登录')])
        ])
    ]);
}

const searchFields = [
    ['主题', 'subject'], ['发件人', 'from'], ['收件人', 'recipient']
];
const dateFields = [['起始日期（UTC）', 'since'], ['结束日期（UTC）', 'until']];

const SearchBar = {
    props: ['mailbox', 'shortcut', 'submitSearch'],
    setup(props) {
        const query = props.mailbox.query;
        const draft = reactive({ ...query, scope: query.scope ?? 'folder' });

        const inputField = (label, name, type = 'text') => h('label', { key: name }, [
            label, h('input', {
                name, type, maxlength: type === 'text' ? 200 : null, value: draft[name] ?? '',
                onInput: event => { draft[name] = event.target.value; }
            })
        ]);
        const selectField = (label, name, values, className) => h('label', { class: className }, [
            label, h('select', {
                name, value: draft[name] ?? '', onChange: event => { draft[name] = event.target.value; }
            }, values.map(([value, text]) => h('option', { value }, text)))
        ]);

        return () => h('form', {
            class: 'search', role: 'search', 'aria-label': '邮件搜索',
            onSubmit: event => {
                event.preventDefault();
                const url = new URL(props.mailbox.clearUrl, window.location.origin);
                url.searchParams.set('search', 'true');
                for (const key of ['scope', 'keyword', 'subject', 'from', 'recipient', 'unread', 'since', 'until']) {
                    if (draft[key]) url.searchParams.set(key, draft[key]);
                }
                props.submitSearch(url);
            }
        }, h('div', { class: 'search-row' }, [
            h('button', { class: 'button quiet search-submit', type: 'submit', 'aria-label': '搜索', title: '搜索' }, icon('search')),
            h('input', {
                type: 'search', name: 'keyword', maxlength: 200, value: draft.keyword ?? '',
                placeholder: '搜索邮件', 'aria-label': '关键词', 'aria-keyshortcuts': 'Control+k Meta+k',
                onInput: event => { draft.keyword = event.target.value; }
            }),
            h('kbd', { class: 'search-shortcut', 'aria-hidden': 'true' }, props.shortcut),
            h('details', { class: 'advanced-search' }, [
                h('summary', {
                    class: ['button quiet', { 'has-filters': props.mailbox.query.hasFilters }],
                    'aria-label': '高级搜索', title: '高级搜索'
                }, icon('filter')),
                h('div', { class: 'advanced-panel' }, [
                    h('h2', '高级搜索'),
                    selectField('搜索范围', 'scope', [['folder', '当前文件夹'], ['mailbox', '整个邮箱']], 'scope-field'),
                    h('div', { class: 'filters' }, [
                        ...searchFields.map(([label, name]) => inputField(label, name)),
                        selectField('阅读状态', 'unread', [['', '全部'], ['unread', '未读'], ['read', '已读']]),
                        ...dateFields.map(([label, name]) => inputField(label, name, 'date'))
                    ]),
                    h('div', { class: 'advanced-actions' }, [
                        mailLink(props.mailbox.clearUrl, 'text-link', '清除条件'),
                        h('button', { class: 'button primary', type: 'submit' }, '应用筛选')
                    ])
                ])
            ])
        ]));
    }
};

function dateLabel(day, today, yesterday) {
    if (day === today) return '今天';
    if (day === yesterday) return '昨天';
    const [year, month, date] = day.split('-');
    return `${year === today.slice(0, 4) ? '' : year + '年'}${Number(month)}月${Number(date)}日`;
}

function messageRow(message, mailbox) {
    const selected = message.id === mailbox.reader?.id;
    return mailLink(message.url, ['message-row', { unread: message.unread, active: selected }], [
        avatar(message.sender, 'message-avatar', message.unread),
        h('span', { class: 'message-copy' }, [
            h('span', { class: 'message-from', title: message.from }, [
                message.starred ? h('span', { class: 'flagged', 'aria-label': '星标' }, '★ ') : null,
                message.unread ? h('span', { class: 'sr-only' }, '未读：') : null, message.sender
            ]),
            h('span', { class: 'message-subject' }, message.subject || '（无主题）')
        ]),
        h('span', { class: 'message-meta' }, [
            h('time', { datetime: message.date, title: utcTimestamp(message.date) }, message.date.slice(11, 16)),
            mailbox.query.search && mailbox.query.scope === 'mailbox'
                ? h('span', { class: 'message-folder', title: message.folder }, message.folder) : null
        ])
    ], { 'aria-current': selected ? 'page' : null, 'data-message-id': message.id });
}

function messageGroups(mailbox) {
    const groups = new Map();
    for (const message of mailbox.messages) {
        const day = message.date.slice(0, 10);
        if (!groups.has(day)) groups.set(day, []);
        groups.get(day).push(message);
    }
    const now = Date.now();
    const today = new Date(now).toISOString().slice(0, 10);
    const yesterday = new Date(now - 86_400_000).toISOString().slice(0, 10);
    return [...groups].map(([day, messages]) => {
        const label = dateLabel(day, today, yesterday);
        return h('div', { class: 'message-group', key: day }, [
            h('h2', label),
            h('ul', { class: 'messages', 'aria-label': label }, messages.map(message =>
                h('li', { key: message.id }, messageRow(message, mailbox))))
        ]);
    });
}

function emptyListText(mailbox) {
    if (!mailbox.query.search) return '此文件夹暂无邮件。';
    return mailbox.nextUrl ? '本批邮件没有匹配结果，可继续搜索较早的邮件。' : '没有符合条件的邮件。';
}

function messageList(mailbox, props) {
    const folder = mailbox.folders.find(item => item.id === mailbox.selectedFolder);
    const searching = mailbox.query.search;
    const context = searching ? (mailbox.query.scope === 'mailbox' ? '整个邮箱' : folder?.name ?? '当前文件夹')
        : folder ? `${folder.totalCount} 封 · ${folder.unreadCount} 未读` : '';
    return h('section', { class: 'message-panel', 'aria-labelledby': 'mail-list-title' }, [
        h('header', { class: 'list-heading' }, [
            h('button', {
                class: 'button quiet sidebar-toggle', type: 'button', 'aria-controls': 'mail-sidebar',
                'aria-expanded': String(!props.collapsed), 'aria-label': '切换文件夹侧栏', title: '切换文件夹侧栏',
                onClick: props.toggleSidebar
            }, icon('sidebar')),
            h('h1', { id: 'mail-list-title', tabindex: -1 }, mailbox.listTitle),
            context ? h('p', { class: 'list-context' }, context) : null,
            searching ? mailLink(mailbox.clearUrl, 'text-link', '清除搜索') : null
        ]),
        h(SearchBar, { key: mailbox.listUrl, mailbox, shortcut: props.shortcut, submitSearch: props.submitSearch }),
        h('div', { class: 'list-scroll' }, mailbox.messages.length
            ? messageGroups(mailbox) : h('p', { class: 'empty-list' }, emptyListText(mailbox))),
        mailbox.nextUrl || mailbox.firstUrl ? h('nav', { class: 'pagination', 'aria-label': '邮件分页' }, [
            mailbox.firstUrl ? mailLink(mailbox.firstUrl, 'button secondary', '回到第一页') : null,
            mailbox.nextUrl ? mailLink(mailbox.nextUrl, 'button secondary', searching ? '继续搜索' : '下一页') : null
        ]) : null
    ]);
}

function utcTimestamp(value) {
    return value.slice(0, 10) + ' ' + value.slice(11, 16) + ' UTC';
}

function messageDetails(reader, files) {
    const headers = [['发件人', reader.from || '未知发件人'], ['收件人', reader.to], ['抄送', reader.cc], ['邮件大小', reader.size]];
    return h('div', { class: 'envelope' }, [
        h('div', { class: 'envelope-row' }, [
            avatar(reader.sender, 'sender-avatar'),
            h('div', { class: 'envelope-sender' }, [
                h('strong', { title: reader.from }, reader.sender),
                reader.to ? h('span', { class: 'envelope-recipient', title: reader.to }, '发送至 ' + reader.to) : null
            ]),
            h('time', { datetime: reader.date }, utcTimestamp(reader.date))
        ]),
        h('div', { class: 'envelope-controls' }, [
            h('details', [
                h('summary', { class: 'text-link' }, '邮件详情'),
                h('dl', { class: 'envelope-fields' }, headers.filter(([, value]) => value)
                    .flatMap(([label, value]) => [h('dt', label), h('dd', value)]))
            ]),
            files.length ? h('a', { class: 'text-link attachment-jump', href: '#attachments' },
                `${files.length} 个附件`) : null
        ])
    ]);
}

function readerBody(reader) {
    const body = reader.htmlDocument ? [
        h('webmail-message-body', { key: reader.id, '.message': reader })
    ] : [reader.textBody.trim() ? h('pre', { class: 'mail-text' }, reader.textBody)
        : h('p', { class: 'empty-list' }, '此邮件没有可显示的正文。')];
    return h('div', { class: 'message-body' }, [
        reader.bodyTruncated ? h('p', { class: 'notice' }, '正文超出显示上限，已截断。') : null,
        ...body
    ]);
}

function attachments(items) {
    return items.length ? h('section', { class: 'attachments', id: 'attachments', 'aria-labelledby': 'attachments-heading' }, [
        h('h2', { id: 'attachments-heading' }, ['附件 ', h('span', items.length)]),
        h('ul', items.map(file => h('li', { key: file.id, class: 'attachment' }, [
            h('span', { class: 'attachment-icon', 'aria-hidden': 'true' }),
            h('span', { class: 'attachment-name' }, [
                file.name, file.sizeLabel ? h('small', { class: 'attachment-size' }, '（' + file.sizeLabel + '）') : null
            ]),
            file.previewUrl ? h('a', {
                href: file.previewUrl, target: '_blank', rel: 'noopener noreferrer', 'aria-label': '预览 ' + file.name
            }, '预览') : null,
            h('a', { href: file.url, download: '', 'aria-label': '下载 ' + file.name }, '下载')
        ])))
    ]) : null;
}

function readerPane(reader, key, actions) {
    if (!reader) return h('section', { class: 'reading-placeholder', 'aria-label': '阅读区' }, [
        h('div', { class: 'empty-mail', 'aria-hidden': 'true' }, icon('inbox')),
        h('h2', '选择一封邮件')
    ]);
    const files = reader.attachments.filter(file => !file.inline);
    return h('section', { key, class: 'reader', 'aria-labelledby': 'reader-title', tabindex: -1 }, [
        h('div', { class: 'reader-toolbar' }, [
            mailLink(reader.returnUrl, 'button quiet reader-back', '返回邮件列表', { title: '返回邮件列表' }),
            h('span', { class: 'reader-folder' }, reader.folder),
            h('details', { class: 'reader-more' }, [
                h('summary', { class: 'button quiet' }, '更多操作'),
                h('a', {
                    class: 'button quiet',
                    href: '/api/webmail/mail/' + encodeURIComponent(reader.id) + '/raw',
                    target: '_blank',
                    rel: 'noopener noreferrer'
                }, '查看原文')
            ])
        ]),
        h('article', { class: 'reader-content' }, [
            h('h1', { id: 'reader-title' }, reader.subject || '（无主题）'),
            messageDetails(reader, files),
            actions.toolbar(reader),
            ...actions.cards(reader),
            readerBody(reader),
            attachments(files)
        ])
    ]);
}

export const MailboxView = {
    props: ['mailbox', 'busy', 'readerLoading', 'collapsed', 'toggleSidebar', 'shortcut', 'submitSearch', 'signOut', 'signingOut', 'reload'],
    setup(props) {
        const actions = useActions(props);
        return () => {
            const mailbox = props.mailbox;
            return h('div', { class: ['mail-shell', { 'has-reader': mailbox.reader || props.readerLoading, 'sidebar-collapsed': props.collapsed }] }, [
                foldersView(mailbox, props.signingOut, props.signOut, actions),
                h('main', { class: 'mail-desk', 'aria-busy': String(props.busy) }, [
                    messageList(mailbox, props),
                    props.readerLoading ? h('section', { class: 'reader reader-loading', 'aria-label': '阅读邮件' },
                        h('div', { class: 'reader-loading-status', role: 'status' }, [
                            h('span', { class: 'reader-spinner', 'aria-hidden': 'true' }), '正在加载邮件...'
                        ]))
                        : readerPane(mailbox.reader, mailbox.reader ? mailbox.reader.id + '|' + mailbox.listUrl : null, actions)
                ]), actions.overlay()
            ]);
        };
    }
};
