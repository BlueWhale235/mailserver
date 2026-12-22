export const fields = { From: '发件人', To: '收件人', Cc: '抄送人', Subject: '主题' }
const systemNames = { inbox: 'INBOX', sent: 'Sent', draft: 'Drafts', junk: 'Junk', trash: 'Trash', archive: 'Archives' }
export const folderName = folder => systemNames[folder.icon] || folder.name

