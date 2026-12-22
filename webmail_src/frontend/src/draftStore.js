let connection

function database() {
  if (!connection) {
    connection = new Promise((resolve, reject) => {
      const open = indexedDB.open('webmail-compose', 1)
      open.onupgradeneeded = () => {
        const store = open.result.createObjectStore('drafts', { keyPath: ['account', 'editor'] })
        store.createIndex('account', 'account')
      }
      open.onerror = () => reject(open.error)
      open.onsuccess = () => resolve(open.result)
    }).catch(error => {
      connection = undefined
      throw error
    })
  }
  return connection
}

async function transaction(operation, mode = 'readwrite') {
  const db = await database()
  return new Promise((resolve, reject) => {
    const tx = db.transaction('drafts', mode)
    tx.onabort = () => reject(tx.error || new Error('本地草稿已变更，请重新选择。'))
    const request = operation(tx.objectStore('drafts'), tx)
    tx.oncomplete = () => resolve(request.result)
  })
}

export const listDrafts = account => transaction(store => store.index('account').getAll(account), 'readonly')
export const saveLocal = record => transaction(store => store.put(record))
export const deleteLocal = (account, editor) => transaction(store => store.delete([account, editor]))

// Never continue another tab's writer. Transfer just the selected snapshot to a fresh key.
export function takeSnapshot(snapshot, editor) {
  return transaction((store, tx) => {
    const key = [snapshot.account, snapshot.editor]
    const get = store.get(key)
    get.onsuccess = () => {
      if (!get.result || get.result.stamp !== snapshot.stamp) return tx.abort()
      if (editor) store.add({ ...get.result, editor })
      store.delete(key)
    }
    return get
  })
}
