import { createDecipheriv, randomBytes } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { createConnection } from 'node:net'
import { attachDesktopChat } from './chat.js'

export const name = 'vpetlink'
export const inject = ['agents']

const endpoint = String.raw`\\.\pipe\VPetLink.DeepSeek`

function readPairing() {
  try {
    const data = JSON.parse(readFileSync(new URL('./status.json', import.meta.url), 'utf8'))
    if (data.Version !== 1 || !['desktop', 'web'].includes(data.Profile)) return
    const key = Buffer.from(data.Secret, 'base64')
    if (key.length === 32) return { profile: data.Profile, key }
  } catch { /* 未配对时使用匿名状态。 */ }
}

function confirm(pairing, challenge, line) {
  if (!challenge) return false
  try {
    const proof = Buffer.from(line, 'base64')
    if (proof.length !== 44) return false
    const client = Buffer.alloc(4)
    client.writeUInt32LE(process.pid)
    const cipher = createDecipheriv('aes-256-gcm', pairing.key, proof.subarray(0, 12))
    cipher.setAAD(client)
    cipher.setAuthTag(proof.subarray(28))
    return Buffer.concat([cipher.update(proof.subarray(12, 28)), cipher.final()]).equals(challenge)
  } catch { return false }
}

export function apply(ctx) {
  if (process.platform !== 'win32') return
  attachDesktopChat(ctx)

  const children = new Map()
  const waits = new Map()
  const results = new Map()
  const ids = new Map()
  const titles = new Map()
  let subscribed = false
  let refreshTitles = false
  let sequence = 0
  let socket, scheduled

  // 状态编号只在本次桥接连接内有效。
  function number(id) {
    if (id == null) return 0
    if (!ids.has(id)) ids.set(id, ++sequence)
    return ids.get(id)
  }

  function rootOf(id) {
    return children.get(id)?.root ?? id
  }

  function remember(id, text, seq) {
    if (typeof text !== 'string' || !text.trim()) return false
    const previous = titles.get(id)
    // 改名事件可能先于同一会话的标题投影到达。
    if (Number.isSafeInteger(previous?.seq) && (!Number.isSafeInteger(seq) || seq < previous.seq)) return true
    const value = text.trim().slice(0, 160).replace(/[\uD800-\uDBFF]$/, '')
    // 恢复会话时，标题事件有时比首次运行状态早一帧。
    titles.set(id, { value, seq, expires: ids.has(id) ? 0 : Date.now() + 4000 })
    return true
  }

  function readTitle(id, session) {
    try {
      session ??= ctx.get('sessions')?.get(id)
      if (!session) return
      const info = ctx.get('sessionTitle')?.get(session)
      if (remember(id, info?.title, info?.eventSeq)) return
    } catch { /* 会话恢复时标题服务可能还未就绪。 */ }
    if (!session) return
    try {
      const projections = ctx.get('sessionProjections')
      const snapshot = projections?.getProjections?.(session, ['title']) ?? projections?.snapshot?.(session, ['title'])
      if (!snapshot?.failure) remember(id, snapshot?.values?.title, snapshot?.asOfSeq)
    } catch { /* 下次心跳重试。 */ }
  }

  function snapshot() {
    const live = new Map()
    const sessions = new Map()
    for (const agent of ctx.agents.list()) {
      if (subscribed && agent.session) sessions.set(agent.id, agent.session)
      if (agent.status !== 'running') continue
      let root = rootOf(agent.id)
      if (root === agent.id) {
        // 插件热加载时，子代理可能已经在运行。
        try { root = ctx.get('subagents')?.rootOf(agent).id ?? root }
        catch { /* 已经离开运行时树。 */ }
      }
      live.set(agent.id, [root, waits.has(agent.id) ? 'waiting' : 'running'])
    }
    for (const [id, child] of children)
      if (!child.local) live.set(id, [child.root, 'running'])

    // 复用本帧的根会话查询。热加载或重连后，用原生状态补齐错过的标题事件。
    const checked = new Set()
    function title(id) {
      if (!checked.has(id) && (refreshTitles || !titles.has(id))) readTitle(id, sessions.get(id))
      checked.add(id)
      return titles.get(id)?.value
    }
    function row(id, root, state) {
      const values = [number(id), id === root ? 0 : number(root), state]
      if (subscribed) values.push(root, title(id), id === root ? null : title(root))
      return values
    }
    const rows = []
    for (const [id, [root, state]] of live)
      rows.push(row(id, root, state))
    for (const [id, [root, state]] of results) {
      if (live.has(id)) continue
      rows.push(row(id, root, state))
      results.delete(id)
    }
    const used = new Set(rows.flatMap(([id, root]) => [id, root]))
    for (const [key, id] of ids) if (!used.has(id)) ids.delete(key)
    for (const [key, title] of titles) {
      if (ids.has(key)) title.expires = 0
      else if (Date.now() >= title.expires) titles.delete(key)
    }
    refreshTitles = false
    return rows
  }

  function flush() {
    scheduled = undefined
    if (!socket || socket.connecting || socket.destroyed || socket.writableNeedDrain) return
    const rows = snapshot()
    let payload = Buffer.from(JSON.stringify(rows))
    if (payload.length > 65536) payload = Buffer.from(JSON.stringify(rows.map(row => row.slice(0, 3))))
    write(payload)
  }

  function write(payload) {
    const header = Buffer.alloc(4)
    header.writeUInt32LE(payload.length)
    socket.write(Buffer.concat([header, payload]))
  }

  function update() {
    if (!scheduled && socket && !socket.connecting) scheduled = setImmediate(flush).unref()
  }

  function connect() {
    if (socket) {
      refreshTitles = subscribed
      return update()
    }
    socket = createConnection(endpoint).unref()
    let buffer = '', challenge, pairing
    socket.on('connect', update)
    socket.on('data', data => {
      buffer += data.toString('ascii')
      if (buffer.length > 256) return socket.destroy()
      while (buffer.includes('\n')) {
        const end = buffer.indexOf('\n')
        const line = buffer.slice(0, end)
        buffer = buffer.slice(end + 1)
        subscribed = confirm(pairing, challenge, line)
        challenge = undefined
        if (line === 'pair' && (pairing = readPairing())) {
          challenge = randomBytes(16)
          write(Buffer.from(JSON.stringify({ profile: pairing.profile, challenge: challenge.toString('base64') })))
        }
        refreshTitles = subscribed
        if (!subscribed) titles.clear()
        update()
      }
    })
    socket.on('drain', update)
    socket.on('error', () => socket.destroy())
    socket.on('close', () => { socket = undefined; results.clear(); titles.clear(); subscribed = false })
  }

  function finish(id, root, reason) {
    waits.delete(id)
    if (socket && !socket.connecting) {
      if (reason === 'completed') results.set(id, [root, 'completed'])
      else if (['error', 'max-tokens', 'blocked', 'refusal'].includes(reason)) results.set(id, [root, 'failed'])
    }
    update()
  }

  ctx.on('agent/status', update)
  ctx.on('agent/disposed', ({ agent }) => { waits.delete(agent.id); update() })
  ctx.on('subagent/start', ({ id, parentSessionId, runId, local }) => {
    children.set(id, { root: rootOf(parentSessionId), runId, local })
    results.delete(id)
    update()
  })
  ctx.on('subagent/end', ({ id, runId, stopReason }) => {
    const child = children.get(id)
    if (child?.runId !== runId) return
    children.delete(id)
    finish(id, child.root, stopReason)
  })

  ctx.on('session/event', ({ id }, { type, data, seq }) => {
    if (type === 'session/title' && subscribed) {
      if (remember(id, data.title, seq)) update()
    } else if (type === 'turn/start') {
      results.delete(id)
    } else if (type === 'turn/end') {
      waits.delete(id)
      if (!children.has(id)) finish(id, id, data.reason.kind)
    } else if (type === 'approval/asked' || type === 'tool/call' && data.name === 'ask_user_question') {
      if (!waits.has(id)) waits.set(id, new Set())
      waits.get(id).add(type === 'approval/asked' ? 'a:' + data.id : 'q:' + data.callId)
      update()
    } else if (type === 'approval/decided' || type === 'tool/result') {
      const key = type === 'approval/decided' ? 'a:' + data.id : 'q:' + data.message.toolCallId
      if (waits.get(id)?.delete(key) && waits.get(id).size === 0) {
        waits.delete(id)
        update()
      }
    }
  })

  // 同一条连接定时重发当前快照，桌宠重启后自动重连。
  connect()
  const timer = setInterval(connect, 4000).unref()
  ctx.effect(() => () => {
    clearInterval(timer)
    clearImmediate(scheduled)
    socket?.destroy()
  })
}
