import { readFileSync } from 'node:fs'
import { createConnection } from 'node:net'
import { basename } from 'node:path'

const provider = 'deepseek-account'
const endpoint = String.raw`\\.\pipe\VPetLink.DeepSeek.Chat`

// 模型请求独立于工作 Agent。只接受本连接的成对文本，不向 DSH 的收件箱投递消息。
export function createDialogue(ctx, secret, signal) {
  const messages = []
  let id, model
  function append(prompt, answer) {
    if (typeof prompt !== 'string' || !prompt || typeof answer !== 'string' || !answer) throw new Error()
    messages.push(
      { role: 'user', content: [{ type: 'text', text: prompt }] },
      { role: 'assistant', id: id + '-' + messages.length, source: { kind: 'model', provider, model },
        content: [{ type: 'text', text: answer }] },
    )
  }

  return async request => {
    if (!id && (request.secret !== secret || !/^vpet-[a-f0-9]{32}$/.test(request.id) ||
        request.type !== 'open' || !Array.isArray(request.history))) throw new Error()
    const choice = ctx.get('agentDefaultModel')?.currentSelection()
    if (choice?.provider !== provider || !choice.model || !ctx.get('llm')) return { error: 'account' }
    if (!id) {
      id = request.id
      model = choice.model
      for (const entry of request.history) {
        if (entry.model !== model) return { error: 'changed' }
        append(entry.prompt, entry.answer)
      }
      return { ready: id }
    }

    if (choice.model !== model) return { error: 'changed' }
    if (request.type === 'ping') return { ready: id }
    if (request.type !== 'send' || typeof request.prompt !== 'string' || !request.prompt) throw new Error()
    const user = { role: 'user', content: [{ type: 'text', text: request.prompt }] }
    const stream = ctx.get('llm').stream({
      provider, model, sessionId: id, reasoningEffort: 'off',
      messages: [...messages, user], tools: [], signal,
    })
    let answer = '', usage, complete = false
    for await (const chunk of stream) {
      if (signal.aborted) throw new Error()
      if (chunk.type === 'block-end') {
        if (chunk.block.type !== 'text') throw new Error()
        answer += chunk.block.text
        if (answer.length > 128 * 1024) throw new Error()
      } else if (chunk.type === 'usage') {
        const { inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens } = chunk.usage
        usage = { inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens }
      } else if (chunk.type === 'finish') {
        if (chunk.reason.kind !== 'stop') return { error: 'failed' }
        complete = true
      }
    }
    if (!complete || !answer.trim()) throw new Error()
    append(request.prompt, answer)
    return { id, model, answer, usage }
  }
}

export function attachDesktopChat(ctx) {
  if (basename(process.execPath).toLowerCase() !== 'deepseek harness.exe') return
  let pairing
  try { pairing = JSON.parse(readFileSync(new URL('./chat.json', import.meta.url), 'utf8')) }
  catch { return }
  if (pairing?.Version !== 1 || !/^[a-f0-9]{32}$/.test(pairing.Secret) ||
      typeof pairing.Desktop !== 'string' || pairing.Desktop.toLowerCase() !== process.execPath.toLowerCase()) return

  const clients = new Set()
  let connecting = false
  function connect() {
    if (connecting || clients.size >= 16) return
    connecting = true
    const client = createConnection(endpoint).unref()
    clients.add(client)
    const controller = new AbortController()
    const exchange = createDialogue(ctx, pairing.Secret, controller.signal)
    let buffer = '', busy = false
    client.setEncoding('utf8')
    client.on('connect', () => {
      connecting = false
      client.setTimeout(10000, () => client.destroy())
    })
    client.on('data', async part => {
      buffer += part
      if (busy || buffer.length > 4 * 1024 * 1024) return client.destroy()
      if (!buffer.endsWith('\n')) return
      busy = true
      try {
        const request = JSON.parse(buffer)
        buffer = ''
        const result = await exchange(request)
        client.setTimeout(0)
        if (result.error) client.end(JSON.stringify(result) + '\n')
        else client.write(JSON.stringify(result) + '\n')
      } catch { client.destroy() }
      finally { busy = false }
    })
    client.on('error', () => client.destroy())
    client.on('close', () => {
      connecting = false
      controller.abort()
      clients.delete(client)
    })
  }

  connect()
  const timer = setInterval(connect, 1500).unref()
  ctx.effect(() => () => {
    clearInterval(timer)
    for (const client of clients) client.destroy()
  })
}
