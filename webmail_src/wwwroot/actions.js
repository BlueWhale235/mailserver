import { RichEditor, serializeFormat, draftFormat } from './editor/editor.js';
import { h, reactive, ref, watch, onUnmounted } from './vendor/vue.runtime-3.5.42.js';

const modes = { new: '写信', reply: '回复', all: '全部回复', forward: '转发' };
const replies = { ACCEPTED: '接受', TENTATIVE: '暂定', DECLINED: '拒绝' };
const frequencies = { DAILY: '天', WEEKLY: '周', MONTHLY: '月', YEARLY: '年' };
function repeatParts(rule) {
    const parts = Object.fromEntries((rule || '').split(';').map(part => part.split('=')));
    return { frequency: parts.FREQ || '', interval: parts.INTERVAL || '1', count: parts.COUNT || '' };
}
function repeatLabel(rule) {
    const { frequency, interval, count } = repeatParts(rule);
    if (!frequencies[frequency]) return '重复会议';
    return '每' + (interval === '1' ? '' : interval) + frequencies[frequency] + '重复' + (count ? '，共 ' + count + ' 次' : '');
}
const utc = value => value ? new Date(value).toISOString().replace(/\.\d+Z$/, 'Z') : null;
function local(value) {
    if (!value || value.length === 10) return value || '';
    const d = new Date(value);
    return new Date(d - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
}
function upload(file) {
    return new Promise((resolve, reject) => {
        const input = new FileReader();
        input.onload = () => resolve({ name: file.name, data: input.result.split(',')[1] });
        input.onerror = () => reject(new Error('无法读取 ' + file.name));
        input.readAsDataURL(file);
    });
}

export function useActions(props) {
    const state = reactive({ modal: '', busy: false, error: '', notice: '', meeting: null, instance: '' });
    const form = ref({});
    const guests = ref(null);
    let timer;
    function notify(text) {
        state.notice = text;
        clearTimeout(timer);
        timer = setTimeout(() => { state.notice = ''; }, 4600);
    }
    onUnmounted(() => clearTimeout(timer));

    async function post(name, data = {}) {
        const result = await fetch('/api/webmail/actions/' + name, {
            method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Webmail-CSRF': props.mailbox.csrfToken },
            body: JSON.stringify(data)
        });
        const json = await result.json().catch(() => null);
        if (result.status === 401) window.dispatchEvent(new Event('webmail-expired'));
        if (result.status === 401) throw new Error('会话已结束，请重新登录后重试。');
        if (!result.ok || !json) throw new Error(json?.message || (result.status === 413 ? '内容过大。' : '操作失败，请重试。'));
        return json;
    }
    async function run(fn) {
        if (state.busy) return;
        state.busy = true;
        state.error = '';
        try { await fn(); }
        catch (e) { if (state.modal) state.error = e.message; else notify(e.message); }
        finally { state.busy = false; }
    }
    watch(() => props.mailbox.reader, async (reader, _, onCleanup) => {
        state.modal = '';
        state.meeting = null;
        state.instance = '';
        let current = true;
        onCleanup(() => { current = false; });
        if (reader?.invitation?.key) {
            const result = await post('meeting-get', reader.invitation.key).catch(() => null);
            if (current) state.meeting = result;
        }
    }, { immediate: true });

    function open(type, data) {
        state.modal = type;
        state.error = '';
        form.value = data;
    }
    function close() {
        if (state.busy || (form.value.dirty && !confirm('放弃未保存的更改？'))) return;
        state.modal = '';
    }
    function button(label, click, style = 'quiet', content = label) {
        return h('button', { type: 'button', class: 'button ' + style, title: label, 'aria-label': label,
            disabled: state.busy || props.busy, onClick: click }, content);
    }
    function field(label, key, type = 'text', options = {}) {
        const area = type === 'textarea';
        const f = form.value;
        return h('label', { class: 'editor-field' }, [label, h(area ? 'textarea' : 'input', {
            type: area ? undefined : type, value: f[key], ...options,
            onInput: e => { f[key] = e.target.value; f.dirty = true; }
        })]);
    }
    function compose(mode, reader) {
        const draft = reader?.draft;
        const replying = mode === 'reply' || mode === 'all';
        const prefix = replying ? 'Re: ' : mode === 'forward' ? 'Fwd: ' : '';
        const title = reader?.subject || '';
        open('mail', {
            mode, requestId: crypto.randomUUID(), source: draft ? reader.draftSource || '0' : reader?.id || '0',
            draftId: draft ? reader.id : '0', to: draft ? reader.to : replying ? reader.replyAddress : '',
            cc: draft ? reader.cc : mode === 'all' ? reader.replyCc.join(', ') : '',
            bcc: draft ? reader.draftBcc : '', text: draft ? reader.draftBody : '',
            subject: draft || title.toLowerCase().startsWith(prefix.trim().toLowerCase()) ? title : prefix + title,
            format: draft ? draftFormat(reader.htmlDocument) : null, preview: false,
            quoteStyle: draft ? reader.draftQuote ? reader.draftPlain ? 'plain' : 'html' : '' : reader ? 'html' : '',
            receipt: draft && reader.draftReceipt, files: [],
            kept: draft || mode === 'forward' ? [...reader.attachments] : []
        });
    }
    function send(draft) {
        return run(async () => {
            const f = form.value;
            const html = serializeFormat(f.format);
            if (!draft && !(f.to + f.cc + f.bcc).trim()) throw new Error('请填写至少一位收件人。');
            if (html.length > 1047552 || f.text.length > 262144)
                throw new Error('正文过长，请精简内容或把大图作为附件发送。');
            if (f.files.length + f.kept.length > 32 || f.files.reduce((n, file) => n + file.size, 0) > 10485760)
                throw new Error('最多 32 个附件，合计不超过 10 MB。');
            const { requestId, mode, source, draftId, to, cc, bcc, text, subject, receipt } = f;
            await post('send', { requestId, mode, source, draftId, to, cc, bcc, text, subject, receipt, draft,
                html, quote: !!f.quoteStyle, plainQuote: f.quoteStyle === 'plain', files: await Promise.all(f.files.map(upload)),
                keepAttachments: f.kept.map(x => x.id) });
            state.modal = '';
            notify(draft ? '已保存到草稿箱' : '邮件已提交发送');
            await props.reload(draftId !== '0' ? props.mailbox.reader.returnUrl : null);
        });
    }
    function mailFields(f) {
        const reader = props.mailbox.reader;
        const chips = list => list.map((file, i) => button(file.name + ' ×', () => {
            list.splice(i, 1);
            f.dirty = true;
        }, 'secondary file-chip'));
        return [
            h('button', { type: 'button', class: 'button ' + (f.receipt ? 'primary' : 'secondary'),
                'aria-pressed': !!f.receipt, onClick: () => { f.receipt = !f.receipt; f.dirty = true; } }, '需要回执'),
            field('收件人', 'to', 'text', { placeholder: '多个邮箱用英文逗号分隔', autofocus: !f.to }),
            h('div', { class: 'editor-pair' }, [field('抄送', 'cc'), field('密送', 'bcc')]),
            field('主题', 'subject', 'text', { maxlength: 998 }),
            h('div', { class: 'compose-pane' }, h(RichEditor, {
                body: f.text, format: f.format, preview: f.preview || state.busy,
                onUpdate: ({ body, bodyFormat }) => { f.text = body; f.format = bodyFormat; f.dirty = true; }
            })),
            h('div', { class: 'action-row' }, [
                button(f.preview ? '继续写信' : '预览正文', () => { f.preview = !f.preview; }, 'secondary'),
                h('label', { class: 'button secondary add-files' }, ['添加附件', h('input', {
                    type: 'file', multiple: true, onChange: e => {
                        f.files.push(...e.target.files);
                        e.target.value = '';
                        f.dirty = true;
                    }
                })]),
                f.mode !== 'new' && h('select', { 'aria-label': '引用格式', value: f.quoteStyle,
                    onChange: e => { f.quoteStyle = e.target.value; f.dirty = true; } }, [
                    h('option', { value: 'html' }, 'HTML 引用原文'), h('option', { value: 'plain' }, '>>> 纯文本引用'),
                    h('option', { value: '' }, '不引用原文')
                ]),
                ...chips(f.kept), ...chips(f.files)
            ]),
            f.quoteStyle && (reader.draft ? h('small', '发送时将从原邮件恢复引用。') :
                h('details', { class: 'quote-preview' }, [
                    h('summary', '查看引用 · ' + reader.from),
                    h('p', new Date(reader.date).toLocaleString() + ' · ' + reader.subject),
                    f.quoteStyle === 'html' && reader.htmlDocument ?
                        h('iframe', { sandbox: '', title: '引用预览', srcdoc: reader.htmlDocument }) :
                        h('pre', f.quoteStyle === 'plain' ? '>>> ' + reader.textBody.split(/\r?\n/).join('\n>>> ') : reader.textBody)
                ]))
        ];
    }
    function editMeeting(m) {
        const start = Math.ceil((Date.now() + 60000) / 1800000) * 1800000;
        open('meeting', { requestId: crypto.randomUUID(), uid: m?.key.uid || '', expectedSequence: m?.sequence || 0,
            title: m?.title || '', location: m?.location || '', description: m?.description || '',
            start: local(m?.start || new Date(start)), end: local(m?.end || new Date(start + 3600000)),
            guests: m?.attendees.map(a => a.address).join(', ') || '', ...repeatParts(m?.recurrenceRule),
            allDay: m?.allDay || false });
    }
    function settings() {
        run(async () => {
            const s = await post('settings-get');
            const enabled = !!s.vacationText && !s.vacationDisabled;
            open('settings', { ...s, enabled, editing: !s.vacationText, always: s.vacationAlways,
                startsAt: local(s.startsAt || new Date()), endsAt: local(s.endsAt || new Date(Date.now() + 7 * 86400000)) });
        });
    }
    function save() {
        if (state.modal === 'meeting' && guests.value && !guests.value.commit({ validate: true })) return;
        if (state.modal === 'mail') return send(false);
        return run(async () => {
            const f = form.value;
            if (state.modal === 'meeting') {
                const { requestId, uid, expectedSequence, title, location, description } = f;
                if (f.frequency && (!/^[1-9]\d?$/.test(f.interval) || (f.count && !/^[1-9]\d{0,2}$/.test(f.count))))
                    throw new Error('重复间隔为 1 至 99，重复总次数为 1 至 999，留空表示不限次数。');
                const recurrenceRule = f.frequency ? 'FREQ=' + f.frequency +
                    (f.interval !== '1' ? ';INTERVAL=' + f.interval : '') + (f.count ? ';COUNT=' + f.count : '') : '';
                if (!title.trim() || !f.guests.trim() || !f.start || f.start >= f.end) throw new Error('请检查主题、参会人和起止时间。');
                const result = await post('meeting-save', { requestId, uid, expectedSequence, title, location, description,
                    recurrenceRule, attendees: f.guests.split(/[,，;；\s]+/).filter(Boolean),
                    start: f.allDay ? f.start : utc(f.start), end: f.allDay ? f.end : utc(f.end) });
                if (uid) state.meeting = result;
                notify('会议邀请已提交');
            } else if (state.modal === 'settings') {
                if (f.enabled && !f.vacationText.trim()) throw new Error('请填写自动回复内容。');
                if (f.enabled && !f.always && (!f.startsAt || !f.endsAt || f.startsAt >= f.endsAt))
                    throw new Error('开启自动回复需要填写有效的开始和结束时间。');
                const latest = await post('settings-get');
                await post('settings-save', { ...latest, vacationText: f.vacationText,
                    vacationDisabled: !f.enabled, vacationAlways: !!f.always,
                    startsAt: utc(f.startsAt), endsAt: utc(f.endsAt), intervalDays: latest.intervalDays });
                notify('设置已保存');
            } else {
                await post('folder', { name: f.name.trim() });
                notify('已创建文件夹');
                await props.reload();
            }
            state.modal = '';
            props.onSaved?.(state.notice);
        });
    }

    function choice(label, key, choices) {
        const f = form.value;
        return h('label', { class: 'editor-field' }, [label, h('select', {
            value: f[key], 'aria-label': label, onChange: e => { f[key] = e.target.value; f.dirty = true; }
        }, Object.entries(choices).map(([value, text]) => h('option', { value }, text)))]);
    }
    function autoReplyFields(f) {
        const schedule = (label, key) => h('div', { class: 'reply-date' }, ['date', 'time'].map(type => {
            const parts = f[key].split('T');
            const index = type === 'date' ? 0 : 1;
            return h('input', { type, 'aria-label': label + (index ? '时间' : '日期'), value: parts[index],
                onInput: e => { parts[index] = e.target.value; f[key] = parts.join('T'); f.dirty = true; } });
        }));
        return h('section', { class: 'auto-reply' }, [
            h('strong', '邮件自动回复'),
            h('div', { class: 'reply-controls' }, [
                h('button', { type: 'button', role: 'switch', class: 'reply-toggle', 'aria-label': '邮件自动回复',
                    'aria-checked': f.enabled, onClick: () => { f.enabled = !f.enabled; f.dirty = true; } }),
                h('p', '开启后，收到来信时将自动向发件人回复以下内容。'),
                f.enabled && h('div', { class: 'reply-copy' }, [
                    f.editing ? h('textarea', { 'aria-label': '自动回复内容', rows: 4, maxlength: 4096,
                        placeholder: '请输入自动回复内容', value: f.vacationText,
                        onInput: e => { f.vacationText = e.target.value; f.dirty = true; } }) : h('p', f.vacationText),
                    button(f.editing ? '预览' : '编辑', () => { f.editing = !f.editing; })
                ]),
                f.enabled && h('label', { class: 'editor-field' }, ['回复时间', h('select', {
                    value: f.always ? 'always' : 'range', 'aria-label': '回复时间',
                    onChange: e => { f.always = e.target.value === 'always'; f.dirty = true; }
                }, [h('option', { value: 'range' }, '在指定时间段启用'), h('option', { value: 'always' }, '一直启用')])]),
                f.enabled && !f.always && h('div', { class: 'reply-range' }, [
                    schedule('开始', 'startsAt'), h('span', '至'), schedule('结束', 'endsAt')
                ])
            ])
        ]);
    }

    function editorFields(f) {
        if (state.modal === 'mail') return mailFields(f);
        if (state.modal === 'folder') return [field('文件夹名称', 'name', 'text', { maxlength: 80, autofocus: true })];
        if (state.modal === 'settings') return [autoReplyFields(f)];
        const type = f.allDay ? 'date' : 'datetime-local';
        return [
            field('会议主题', 'title', 'text', { autofocus: true, maxlength: 255 }),
            props.ComposeRecipients ? h(props.ComposeRecipients, {
                ref: guests, id: 'meeting-guests', label: '参会邮箱', required: true, readonly: !!f.uid, modelValue: f.guests,
                'onUpdate:modelValue': value => { f.guests = value; f.dirty = true; }
            }) : field('参会邮箱', 'guests', 'text', { readonly: !!f.uid, placeholder: '多个邮箱用逗号分隔' }),
            h('div', { class: 'editor-pair' }, [field('开始（本地时间）', 'start', type),
                field(f.allDay ? '结束（不含当天）' : '结束（本地时间）', 'end', type)]),
            field('地点', 'location'), field('会议说明', 'description', 'textarea', { rows: 4 }),
            choice('重复频率', 'frequency', { '': '不重复', DAILY: '每天', WEEKLY: '每周', MONTHLY: '每月', YEARLY: '每年' }),
            f.frequency && h('div', { class: 'editor-pair' }, [
                field('重复间隔（' + frequencies[f.frequency] + '）', 'interval', 'number', { min: 1, max: 99, required: true }),
                field('重复总次数', 'count', 'number', { min: 1, max: 999, placeholder: '留空表示不限次数' })
            ])
        ];
    }
    function overlay() {
        if (!state.modal) return state.notice ? h('div', { class: 'action-toast', role: 'status' }, state.notice) : null;
        const f = form.value;
        if (state.modal === 'cancelMeeting') return cancelMeetingDialog(f);
        const title = { mail: f.draftId && f.draftId !== '0' ? '编辑草稿' : modes[f.mode],
            meeting: f.uid ? '修改会议' : '新建会议', folder: '新建文件夹', settings: '邮箱设置' }[state.modal];
        return h('dialog', { class: 'editor', 'aria-label': title, onVnodeMounted: v => v.el.showModal(),
            onCancel: e => { e.preventDefault(); close(); } }, [
            h('header', [h('h2', title), button('关闭', close, 'quiet', '×')]),
            h('div', { class: 'editor-scroll', inert: state.busy }, editorFields(f)),
            state.error && h('p', { class: 'notice', role: 'alert' }, state.error),
            h('footer', [state.modal === 'mail' && button('保存草稿', () => send(true), 'secondary'),
                button(state.busy ? '处理中…' : ({ mail: '发送', meeting: '发送邀请' }[state.modal] || '保存'), save, 'primary')])
        ]);
    }
    function quick() {
        const tool = (label, path, click, style = 'quiet') => button(label, click, style, [
            h('svg', { viewBox: '0 0 24 24', width: 17, height: 17, fill: 'none', stroke: 'currentColor',
                'stroke-width': 1.7, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }, h('path', { d: path })),
            h('span', label)
        ]);
        return h('div', { class: 'quick-actions' }, [
            tool('写信', 'M15 5l4 4M4 20l5-1L21 7l-4-4L5 15z', () => compose('new'), 'primary'),
            tool('会议', 'M3 5h18v16H3zM3 10h18M8 3v4M16 3v4M8 15h3', () => editMeeting()),
            tool('新建文件夹', 'M3 5h7l2 3h9v12H3zM9 14h6M12 11v6', () => open('folder', { name: '' })),
            tool('邮箱设置', 'M3 7h5m5 0h8M3 17h9m5 0h4M8 5h5v4H8zM12 15h5v4h-5z', settings)
        ]);
    }
    function toolbar(reader) {
        const change = (action, folderId) => run(async () => {
            await post('change', { action, folderId, messageId: reader.id });
            await props.reload(['move', 'archive', 'trash'].includes(action) ? reader.returnUrl : null);
            notify('邮件已更新');
        });
        return h('div', { class: 'action-row mail-tools' }, [
            ...(reader.draft ? [button('继续编辑', () => compose(reader.draftMode || 'new', reader), 'primary')] :
                ['reply', 'all', 'forward'].map(mode => button(modes[mode], () => compose(mode, reader), 'secondary'))),
            button(reader.starred ? '取消星标' : '加星标', () => change(reader.starred ? 'unstar' : 'star'),
                reader.starred ? 'quiet flagged' : 'quiet', reader.starred ? '★' : '☆'),
            button(reader.unread ? '标为已读' : '标为未读', () => change(reader.unread ? 'seen' : 'unseen')),
            button('归档', () => change('archive')), button('移到垃圾箱', () => change('trash')),
            h('select', { 'aria-label': '移动到', disabled: state.busy, onChange: e => {
                const id = e.target.value;
                e.target.value = '';
                if (id) change('move', id);
            } }, [h('option', { value: '' }, '移动到…'), ...props.mailbox.folders.map(x => h('option', { value: x.id }, x.name))])
        ]);
    }

    function cancelMeetingDialog({ meeting, instance }) {
        const subject = instance ? '本次会议' : meeting.recurrenceRule ? '整个系列的会议' : '会议';
        const confirmCancellation = () => run(async () => {
            const result = await post('meeting-cancel', {
                uid: meeting.key.uid, expectedSequence: meeting.sequence,
                recurrenceId: instance && !meeting.allDay ? utc(instance) : instance
            });
            if (state.meeting?.key.uid === meeting.key.uid) state.meeting = result;
            state.modal = '';
            notify('已提交取消通知');
        });
        return h('dialog', {
            class: 'editor meeting-cancel-dialog', 'aria-labelledby': 'cancel-title', 'aria-describedby': 'cancel-details',
            onVnodeMounted: v => v.el.showModal(),
            onCancel: e => { e.preventDefault(); close(); }
        }, [
            h('header', [h('h2', { id: 'cancel-title' }, '确认取消' + subject + '？'), button('关闭', close, 'quiet', '×')]),
            h('div', { id: 'cancel-details' }, [
                h('strong', meeting.title),
                h('p', (instance || local(meeting.start)).replace('T', ' ') + (meeting.location ? ' · ' + meeting.location : '')),
                h('p', '确认后将向所有参会人发送取消通知。' + (instance ? '其他场次不受影响。' : ''))
            ]),
            state.error && h('p', { class: 'notice', role: 'alert' }, state.error),
            h('footer', [
                h('button', { type: 'button', class: 'button secondary', autofocus: true, disabled: state.busy, onClick: close }, '保留会议'),
                button(state.busy ? '取消中…' : '确认取消', confirmCancellation, 'primary')
            ])
        ]);
    }

    function meetingCard(invitation) {
        const m = state.meeting || invitation;
        const owner = m.key.organizer === props.mailbox.address;
        const respond = status => run(async () => {
            const recurrenceId = state.instance ? m.allDay ? state.instance : utc(state.instance) : '';
            state.meeting = await post('meeting-reply', { key: m.key, sequence: m.sequence, recurrenceId, status });
            notify('已提交会议回复');
        });
        const counts = Object.fromEntries([...Object.keys(replies), 'NEEDS-ACTION'].map(status =>
            [status, m.attendees.filter(a => a.status === status).length]));
        const pending = counts['NEEDS-ACTION'];
        const displayTime = value => local(value).replace('T', ' ');
        const guestRow = (a, history = false) => h('li', [
            h('span', a.address + '（' + (replies[a.status] || '未回复') + '）'),
            a.affiliation && h('small', a.affiliation === 'internal' ? '内部' : '外部'),
            history && a.sequence !== m.sequence && h('small', '版本 ' + a.sequence),
            history && a.recurrenceId && h('small', '场次 ' + displayTime(a.recurrenceId)),
            a.repliedAt && h('time', { datetime: a.repliedAt }, displayTime(a.repliedAt))
        ]);
        const remind = () => run(async () => {
            if (Date.parse(m.remindedAt) > Date.now() - 300000) return notify('距离上次提醒不足 5 分钟，请稍后再试');
            if (!window.confirm('确认向仍未回复的参会人重新发送邀请？当前共 ' + pending + ' 人。')) return;
            const result = await post('meeting-remind', { uid: m.key.uid, expectedSequence: m.sequence });
            if (state.meeting?.key.uid === m.key.uid) state.meeting = result;
            notify('会议提醒已提交');
        });
        return h('section', { class: 'feature-card' }, [
            h('strong', (m.cancelled ? '已取消 · ' : '会议 · ') + m.title),
            h('p', [local(m.start).replace('T', ' '), local(m.end).replace('T', ' ')].join(' – ') + '  ' + m.location),
            h('p', '组织者 ' + m.key.organizer),
            h('div', { class: 'attendance-counts' }, Object.entries(counts).map(([status, count]) =>
                h('span', { class: status }, (replies[status] || '未回复') + ' ' + count))),
            h('ul', { class: 'attendance-list' }, m.attendees.map(a => guestRow(a))),
            owner && m.history?.length > 0 && h('details', [
                h('summary', '回复历史（' + m.history.length + '）'),
                h('ul', { class: 'attendance-list' }, m.history.map(a => guestRow(a, true)))
            ]),
            owner && m.remindedAt && h('small', '上次提醒 ' + displayTime(m.remindedAt)),
            m.recurrenceRule && h('p', repeatLabel(m.recurrenceRule)),
            ...m.cancelledInstances.map(x => h('p', '已取消 · ' + local(x))),
            ...m.instanceReplies.map(a => h('p', local(a.recurrenceId) + ' · ' + a.address + ' · ' + replies[a.status])),
            !state.meeting ? h('small', '仅预览邮件中的邀请，未取得可操作的会议记录。') : !m.cancelled && [
                m.recurrenceRule && h('label', ['指定某次开始时间（留空处理整个系列）', h('input', {
                    type: m.allDay ? 'date' : 'datetime-local', value: state.instance, onInput: e => { state.instance = e.target.value; }
                })]),
                h('div', { class: 'action-row' }, owner ? [
                    !state.instance && pending > 0 && button('提醒未回复人员', remind, 'secondary'),
                    !state.instance && button('修改会议', () => editMeeting(m), 'secondary'),
                    button('取消会议', () => open('cancelMeeting', { meeting: m, instance: state.instance }))
                ] : Object.entries(replies).map(([key, label]) => button(label, () => respond(key), 'secondary')))
            ]
        ]);
    }
    function cards(reader) {
        function consent(name, label) {
            return button(label, () => run(async () => {
                if (!confirm('确认' + label + '？')) return;
                const result = await post(name, { messageId: reader.id, confirm: true });
                notify(result.sent ? '请求已提交' : '没有重复发送');
            }), 'secondary');
        }
        return [
            reader.invitation && meetingCard(reader.invitation),
            ...reader.contacts.map(c => h('section', { class: 'feature-card' }, [
                h('strong', '联系人 · ' + c.name), h('p', c.phones.join('、')),
                ...c.emails.map(address => button(address, () => { if (props.writeTo) return props.writeTo(address); compose('new'); form.value.to = address; }))
            ])),
            (reader.receiptRequested || reader.hasUnsubscribe) && h('div', { class: 'action-row' }, [
                reader.receiptRequested && consent('receipt', '发送已读回执'),
                reader.hasUnsubscribe && consent('unsubscribe', '退订邮件')
            ])
        ];
    }
    return { quick, overlay, toolbar, cards, settings, state, save, fields: () => editorFields(form.value), meeting: () => editMeeting(), folder: () => open('folder', { name: '' }) };
}
