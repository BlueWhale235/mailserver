export const folders = [
  { id: 'inbox', name: '收件箱', icon: 'inbox' },
  { id: 'starred', name: '星标邮件', icon: 'star' },
  { id: 'sent', name: '已发送', icon: 'send' },
  { id: 'drafts', name: '草稿箱', icon: 'file' },
  { id: 'trash', name: '已删除', icon: 'trash' },
  { id: 'spam', name: '垃圾邮件', icon: 'warning' },
]

export const demoAddress = 'you@workspace.example'

const seed = [
  ['林若宁', '设计评审 · 周五议程', '我把本周评审的议程和需要提前阅读的材料整理好了。我们周五上午见。', '10:42', '今天', 'green', true, true, ['评审议程.pdf']],
  ['陈宇航', '产品周报：十一月第 4 周', '更新了本周进展和下周的优先事项，有空可以看一下。', '09:18', '今天', 'blue', true, false],
  ['项目协作组', '十二月项目排期已更新', '新的里程碑已同步到项目文档，请各位确认负责事项。', '08:36', '今天', 'peach', true, false],
  ['方小满', '周会纪要和待办', '这封邮件附上周会记录，待办的负责人和时间也一并标注了。', '16:24', '昨天', 'lavender', false, true, ['周会纪要.pdf']],
  ['许闻', '关于新版帮助中心的反馈', '我体验了几个常用的入口，整理了三点可以调整的地方。', '14:07', '昨天', 'yellow', false, false],
  ['行政团队', '办公区设备维护安排', '本周六上午会进行设备维护，有临时办公需求的同事可提前联系。', '11:02', '昨天', 'blue', false, false],
  ['沈安', '下周访谈名单与你确认', '访谈对象和时间已经初步排好，想请你一起看看。', '11/26', '更早', 'green', false, false],
  ['文档工作组', '工作台操作手册更新', '新版手册补充了常见问题和几种移动端操作。', '11/25', '更早', 'peach', false, false],
  ['剪辑小组', '片头试映', '', '11/24', '更早', 'blue', false, false, ['片头试映.mp4']],
]

const details = {
  '设计评审 · 周五议程': '周五 10:00 在二楼会议室见，预计 40 分钟。\n\n10:00 — 10:10　回顾上次评审留下的两个问题\n10:10 — 10:30　走查桌面和手机上的收件流程\n10:30 — 10:40　确定修改项和负责人\n\n请提前看一下附件里的议程。如果还有想讨论的问题，周四下班前回复我就好。',
  '产品周报：十一月第 4 周': '这周完成了搜索结果页的第一轮测试。参与测试的同事都能找到目标邮件，有两位提到长主题在手机上不容易读全。\n\n下周先调整标题换行，再复测从正文返回列表的流程。周三之前，我会把两次测试记录放在一起发给大家。',
  '十二月项目排期已更新': '第一周收集反馈，第二周修订原型，第三周安排体验测试。\n\n请各小组在周三前确认可参与测试的半天时间，直接回复这封邮件即可。',
  '周会纪要和待办': '今天定下两件事：若宁整理评审材料，我来联系下周参加访谈的同事。\n\n完整记录在附件里。请大家核对自己名下的事项，时间有冲突的话，我们明天上午一起调整。',
  '关于新版帮助中心的反馈': '我试了从手机上找回草稿。第一次在搜索框里输入了“没发出去的信”，第二次才想到去草稿箱。建议把这个常见问法也加到帮助条目里。',
  '办公区设备维护安排': '维护时间为周六 9:00 至 11:30。二楼打印区和会议室投影设备将暂停使用，一楼会议室可以照常预约。',
  '下周访谈名单与你确认': '目前有四位同事方便参加，两位使用手机处理邮件，两位主要使用桌面浏览器。每次约 25 分钟。请告诉我你方便参加周二上午还是周三下午的场次。',
  '工作台操作手册更新': '这次补充了如何查找历史邮件、继续编辑草稿，以及如何在手机上返回原来的收件位置。培训时可以按这三个场景演示。',
}

export function createDemoMail() {
  return seed.map(([sender, subject, summary, time, group, tone, unread, starred, attachments = []], index) => ({
    id: `demo-${index + 1}`,
    folder: 'inbox',
    sender,
    from: `colleague${index + 1}@workspace.example`,
    to: demoAddress,
    subject,
    body: summary ? `大家好，\n\n${summary}\n\n${details[subject]}\n\n${sender}` : '',
    summary,
    time,
    group,
    tone,
    unread,
    starred, flagColor: "",
    attachments,
  }))
}

export function blankDraft() {
  return { to: '', cc: '', bcc: '', subject: '', body: '', bodyFormat: null, separate: false, attachments: [], attachmentSizes: {} }
}

const storageKey = 'mail-workspace-preview-v1'

export function loadDemoMail() {
  try {
    const data = JSON.parse(localStorage.getItem(storageKey))
    if (Array.isArray(data)) {
      const sample = createDemoMail().find(mail => mail.id === 'demo-9')
      return data.some(mail => mail.id === sample.id) ? data : [...data, sample]
    }
  } catch {
    // The preview also runs when browser storage is unavailable.
  }
  return createDemoMail()
}

export function persistDemoMail(messages) {
  try {
    localStorage.setItem(storageKey, JSON.stringify(messages))
  } catch {
    return false
  }
  return true
}
