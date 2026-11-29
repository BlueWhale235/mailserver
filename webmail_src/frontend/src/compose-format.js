export const recipientFields = [['to', '收件人'], ['cc', '抄送'], ['bcc', '密送']];
export const splitAddresses = value => value.trim().split(/[\s,;，；]+/).filter(Boolean);
export const sizeLabel = size => size < 1024 ? `${size} B`
    : size < 1024 * 1024 ? `${(size / 1024).toFixed(1)} KiB` : `${(size / 1024 / 1024).toFixed(1)} MiB`;
