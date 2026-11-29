/**
 * GigaChat provider for OpenCode.
 *
 * GigaChat's REST API looks like OpenAI but differs in ways a plain
 * OpenAI-compatible provider cannot handle:
 *  - credentials are an "authorization key" that must be exchanged for an
 *    OAuth access token that lives ~30 minutes
 *  - tool calling uses the legacy `functions` / `function_call` shape
 *  - responses carry `function_call` + `functions_state_id`, not `tool_calls`
 *  - TLS is signed by the Russian Trusted Root CA, which no public trust store
 *    ships and which the Bun runtime cannot be told about at runtime
 *
 * So this plugin runs a small loopback HTTP server that speaks OpenAI to
 * OpenCode and GigaChat upstream, with an explicit CA bundle for the upstream
 * calls. Nothing outside this file needs to know about the quirks.
 *
 * Credentials: GIGACHAT_AUTH_KEY env var, or ~/.config/opencode/gigachat.key
 */
import { appendFileSync, existsSync, mkdirSync, readFileSync, statSync, writeFileSync } from "node:fs"
import { createServer, type IncomingMessage, type ServerResponse } from "node:http"
import { basename, join } from "node:path"
import { homedir, tmpdir } from "node:os"
import { randomUUID } from "node:crypto"
import { pathToFileURL } from "node:url"

const PROVIDER_ID = "gigachat"
const API_BASE = process.env.GIGACHAT_API_BASE ?? "https://api.giga.chat/v1"
const OAUTH_URL = "https://ngw.devices.sberbank.ru:9443/api/v2/oauth"
const SCOPE = process.env.GIGACHAT_SCOPE ?? "GIGACHAT_API_PERS"
const PORT = Number(process.env.GIGACHAT_PROXY_PORT ?? 47822)
const CALL_PREFIX = "call_"

const DROP_BODY_FIELDS = [
  "tools",
  "tool_choice",
  "parallel_tool_calls",
  "stream_options",
  "response_format",
  "logit_bias",
  "logprobs",
  "top_logprobs",
  "reasoning_effort",
  "prompt_cache_key",
  "verbosity",
  "store",
  "metadata",
  "service_tier",
  "prediction",
]

const MODELS = [
  "GigaChat-3-Ultra",
  "GigaChat-3-Pro",
  "GigaChat-3-Lightning",
  "GigaChat-2-Max",
  "GigaChat-2-Pro",
  "GigaChat-2",
]

let authKey: string | undefined
let caBundle: string[] | undefined

type Shared = {
  server?: import("node:http").Server
  handler?: (request: IncomingMessage, response: ServerResponse) => void
  token?: string
  tokenExpiresAt?: number
  inflight?: Promise<string>
}

// Plugin reloads re-run setup in the same process, and OpenCode loads one
// instance per location. Keep the listener and the token on globalThis so they
// are shared instead of duplicated.
const shared = ((globalThis as unknown as { __gigachat?: Shared }).__gigachat ??= {})

function log(message: string) {
  try {
    const file = join(tmpdir(), "gigachat-debug.log")
    if (existsSync(file) && statSync(file).size > 512_000) writeFileSync(file, "")
    appendFileSync(file, `${new Date().toISOString()} ${message}\n`)
  } catch {
    /* diagnostics must never break the provider */
  }
}

function readAuthKey(): string {
  if (authKey) return authKey
  if (process.env.GIGACHAT_AUTH_KEY) {
    authKey = process.env.GIGACHAT_AUTH_KEY.trim()
    return authKey
  }
  const candidates = [
    join(homedir(), ".config", "opencode", "gigachat.key"),
    join(process.env.XDG_CONFIG_HOME ?? "", "opencode", "gigachat.key"),
    join(homedir(), ".gigachat.key"),
  ]
  for (const file of candidates) {
    if (!file || !existsSync(file)) continue
    const value = readFileSync(file, "utf8").trim()
    if (value) {
      authKey = value
      return authKey
    }
  }
  throw new Error("GigaChat auth key not found: set GIGACHAT_AUTH_KEY or write ~/.config/opencode/gigachat.key")
}

function readCaBundle(): string[] | undefined {
  if (caBundle) return caBundle
  const file = join(homedir(), ".config", "opencode", "certs", "russian-trusted-ca.pem")
  if (!existsSync(file)) return undefined
  const pem = readFileSync(file, "utf8")
  caBundle = pem.match(/-----BEGIN CERTIFICATE-----[\s\S]*?-----END CERTIFICATE-----/g) ?? undefined
  return caBundle
}

/** Bun accepts a per-request `tls.ca`; plain fetch falls back to NODE_EXTRA_CA_CERTS. */
function gcFetch(url: string, init: Record<string, unknown> = {}): Promise<Response> {
  const ca = readCaBundle()
  const bun = (globalThis as unknown as { Bun?: { fetch: typeof fetch } }).Bun
  if (bun?.fetch && ca?.length) {
    return bun.fetch(url, { ...init, tls: { ca: ca.join("\n") } } as RequestInit) as Promise<Response>
  }
  return fetch(url, init as RequestInit)
}

async function fetchToken(attempt = 0): Promise<string> {
  const response = await gcFetch(OAUTH_URL, {
    method: "POST",
    headers: {
      "Content-Type": "application/x-www-form-urlencoded",
      Accept: "application/json",
      RqUID: randomUUID(),
      Authorization: "Basic " + readAuthKey(),
    },
    body: "scope=" + SCOPE,
  })
  if (response.status === 429 && attempt < 3) {
    await sleep(1500 * (attempt + 1))
    return fetchToken(attempt + 1)
  }
  const text = await response.text()
  if (!response.ok) throw new Error(`GigaChat OAuth failed (${response.status}): ${text.slice(0, 300)}`)
  const data = JSON.parse(text) as { access_token: string; expires_at: number }
  shared.token = data.access_token
  shared.tokenExpiresAt = data.expires_at
  log(`access token renewed, valid ${Math.round((data.expires_at - Date.now()) / 60000)} min`)
  return data.access_token
}

async function getToken(force = false): Promise<string> {
  if (!force && shared.token && (shared.tokenExpiresAt ?? 0) - 60_000 > Date.now()) return shared.token
  if (shared.inflight) return shared.inflight
  shared.inflight = fetchToken().finally(() => {
    shared.inflight = undefined
  })
  return shared.inflight
}

// ---------------------------------------------------------------- translation

type Json = Record<string, unknown>

function parseArgs(args: unknown): Record<string, unknown> {
  if (args && typeof args === "object") return args as Record<string, unknown>
  if (typeof args === "string") {
    try {
      return JSON.parse(args) as Record<string, unknown>
    } catch {
      return {}
    }
  }
  return {}
}

function textOf(content: unknown): string {
  if (typeof content === "string") return content
  if (Array.isArray(content)) {
    return content
      .map((part) => {
        if (typeof part === "string") return part
        if (part && typeof part === "object") {
          const value = part as Record<string, unknown>
          if (typeof value.text === "string") return value.text
          if (value.type === "file") return `[file: ${String(value.name ?? value.mime ?? "attachment")}]`
        }
        return ""
      })
      .filter(Boolean)
      .join("\n")
  }
  if (content === null || content === undefined) return ""
  return JSON.stringify(content)
}

function callIdOf(stateId: string | undefined): string {
  return CALL_PREFIX + (stateId || randomUUID())
}

/**
 * GigaChat rejects a function result that is not valid JSON with
 * 422 "invalid function result json string". Tool output in OpenCode is
 * usually plain text, so wrap it into a JSON string literal.
 */
function asJsonResult(value: string): string {
  if (!value) return '""'
  try {
    JSON.parse(value)
    return value
  } catch {
    return JSON.stringify(value)
  }
}

function stateIdOf(callId: unknown): string | undefined {
  if (typeof callId !== "string") return undefined
  return callId.startsWith(CALL_PREFIX) ? callId.slice(CALL_PREFIX.length) : undefined
}

function toGigaChatRequest(body: Json): Json {
  const out: Json = { ...body }

  const tools = out.tools
  if (Array.isArray(tools) && tools.length > 0) {
    out.functions = tools
      .map((tool) => (tool && typeof tool === "object" ? (tool as Json).function : undefined))
      .filter((fn): fn is Json => Boolean(fn))
      // GigaChat rejects unknown keys such as OpenAI's `strict` inside a spec.
      .map((fn) => {
        const spec: Json = { name: fn.name }
        if (fn.description !== undefined) spec.description = fn.description
        if (fn.parameters !== undefined) spec.parameters = fn.parameters
        return spec
      })
  }

  const choice = out.tool_choice
  if (choice === "none") out.function_call = "none"
  else if (choice === "required") out.function_call = "auto"
  else if (choice === "auto" || choice === undefined) {
    if (Array.isArray(out.functions) && out.functions.length > 0) out.function_call = "auto"
  } else if (typeof choice === "object" && choice !== null) {
    const fn = (choice as Json).function as Json | undefined
    out.function_call = fn?.name ? { name: fn.name } : "auto"
  }

  for (const field of DROP_BODY_FIELDS) delete out[field]
  if (out.max_completion_tokens !== undefined && out.max_tokens === undefined) {
    out.max_tokens = out.max_completion_tokens
  }
  delete out.max_completion_tokens

  const messages = out.messages
  if (!Array.isArray(messages)) return out

  const nameByCallId = new Map<string, string>()
  for (const raw of messages) {
    const message = raw as Json
    if (message?.role !== "assistant" || !Array.isArray(message.tool_calls)) continue
    for (const call of message.tool_calls as Json[]) {
      const id = call?.id
      const name = (call?.function as Json | undefined)?.name
      if (typeof id === "string" && typeof name === "string") nameByCallId.set(id, name)
    }
  }

  const converted: Json[] = []
  // GigaChat wants each `function` message right after the assistant call that
  // produced it, so pair calls with their results instead of preserving the
  // flat OpenAI order.
  const resultByCallId = new Map<string, Json>()
  for (const raw of messages) {
    const message = raw as Json
    if (message?.role === "tool" && message.tool_call_id !== undefined) {
      resultByCallId.set(String(message.tool_call_id), message)
    }
  }
  const consumed = new Set<Json>()

  for (const raw of messages) {
    const message = raw as Json
    if (!message || typeof message !== "object") continue

    if (message.role === "tool") {
      if (consumed.has(message)) continue
      converted.push({
        role: "function",
        name: nameByCallId.get(String(message.tool_call_id ?? "")) ?? String(message.name ?? "tool"),
        content: asJsonResult(textOf(message.content)),
      })
      continue
    }

    if (message.role === "assistant" && Array.isArray(message.tool_calls) && message.tool_calls.length > 0) {
      for (const call of message.tool_calls as Json[]) {
        const fn = call?.function as Json | undefined
        const entry: Json = {
          role: "assistant",
          content: textOf(message.content),
          function_call: { name: String(fn?.name ?? "tool"), arguments: parseArgs(fn?.arguments) },
        }
        const stateId = stateIdOf(call?.id)
        if (stateId) entry.functions_state_id = stateId
        converted.push(entry)

        const result = resultByCallId.get(String(call?.id ?? ""))
        if (result) {
          consumed.add(result)
          converted.push({
            role: "function",
            name: String(fn?.name ?? "tool"),
            content: asJsonResult(textOf(result.content)),
          })
        }
      }
      continue
    }

    if (message.role === "user" || message.role === "system" || message.role === "assistant") {
      const entry: Json = { role: message.role, content: textOf(message.content) }
      if (message.role === "assistant" && message.function_call && typeof message.function_call === "object") {
        entry.function_call = message.function_call
        if (typeof message.functions_state_id === "string") entry.functions_state_id = message.functions_state_id
      }
      converted.push(entry)
      continue
    }

    converted.push({ role: "user", content: textOf(message.content) })
  }
  out.messages = converted
  return out
}

function rewriteMessage(message: Json): void {
  const call = message.function_call as Json | undefined
  if (call && typeof call === "object") {
    message.tool_calls = [
      {
        index: 0,
        id: callIdOf(typeof message.functions_state_id === "string" ? message.functions_state_id : undefined),
        type: "function",
        function: { name: String(call.name ?? "tool"), arguments: JSON.stringify(call.arguments ?? {}) },
      },
    ]
    delete message.function_call
  }
  delete message.functions_state_id
  if (Array.isArray(message.tool_calls)) {
    ;(message.tool_calls as Json[]).forEach((entry, index) => {
      entry.index = index
    })
  }
  if (message.role === undefined) message.role = "assistant"
}

function rewriteCompletion(payload: Json): void {
  const choices = payload.choices
  if (!Array.isArray(choices)) return
  for (const choice of choices as Json[]) {
    const target = (choice.message ?? choice.delta) as Json | undefined
    if (target) rewriteMessage(target)
    if (choice.finish_reason === "function_call") choice.finish_reason = "tool_calls"
  }
}

function rewriteSseBlock(block: string): string {
  return block
    .split("\n")
    .map((line) => {
      if (!line.startsWith("data:")) return line
      const raw = line.slice(5).trim()
      if (!raw || raw === "[DONE]") return line
      try {
        const payload = JSON.parse(raw) as Json
        rewriteCompletion(payload)
        return "data: " + JSON.stringify(payload)
      } catch {
        return line
      }
    })
    .join("\n")
}

function sseTransform(): TransformStream<Uint8Array, Uint8Array> {
  const decoder = new TextDecoder()
  const encoder = new TextEncoder()
  let buffer = ""
  return new TransformStream({
    transform(chunk, controller) {
      buffer += decoder.decode(chunk, { stream: true })
      for (;;) {
        const index = buffer.indexOf("\n\n")
        if (index === -1) break
        const block = buffer.slice(0, index)
        buffer = buffer.slice(index + 2)
        controller.enqueue(encoder.encode(rewriteSseBlock(block) + "\n\n"))
      }
    },
    flush(controller) {
      if (buffer.trim()) controller.enqueue(encoder.encode(rewriteSseBlock(buffer) + "\n\n"))
    },
  })
}

// -------------------------------------------------------------------- upstream

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

async function upstreamChat(body: Json, attempt = 0, forceToken = false): Promise<Response> {
  const response = await gcFetch(API_BASE + "/chat/completions", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Accept: body.stream ? "text/event-stream" : "application/json",
      Authorization: "Bearer " + (await getToken(forceToken)),
    },
    body: JSON.stringify(toGigaChatRequest(body)),
  })
  // Rate limited on cheap plans: back off and retry.
  if (response.status === 429 && attempt < 2) {
    await sleep(1200 * (attempt + 1))
    return upstreamChat(body, attempt + 1)
  }
  // Expired or revoked token: drop the cache and retry once.
  if (response.status === 401 && attempt < 1) {
    shared.token = ""
    shared.tokenExpiresAt = 0
    return upstreamChat(body, attempt + 1, true)
  }
  return response
}

// ---------------------------------------------------------------------- images

const IMAGE_MODEL = process.env.GIGACHAT_IMAGE_MODEL ?? "GigaChat-2-Max"

/**
 * GigaChat has no OpenAI /images/generations. Instead the chat model calls the
 * built-in `text2image` function and returns `<img src="<file-id>"/>`, and the
 * bytes are fetched from /files/<id>/content.
 */
async function generateImage(prompt: string, attempt = 0): Promise<Uint8Array> {
  const response = await upstreamChat({
    model: IMAGE_MODEL,
    messages: [{ role: "user", content: prompt }],
    function_call: "auto",
    stream: false,
  })
  const text = await response.text()
  if (response.status >= 500 && attempt < 1) {
    await sleep(1500)
    return generateImage(prompt, attempt + 1)
  }
  if (!response.ok) throw new Error(`GigaChat image request failed (${response.status}): ${text.slice(0, 300)}`)

  let content = ""
  try {
    const payload = JSON.parse(text) as Json
    const message = (payload.choices as Json[] | undefined)?.[0]?.message as Json | undefined
    content = typeof message?.content === "string" ? message.content : ""
  } catch {
    content = text
  }

  const fileID = content.match(/<img[^>]*src="([0-9a-fA-F-]{8,})"/)?.[1]
  if (!fileID) {
    throw new Error(`GigaChat returned no image: ${content.replace(/\s+/g, " ").slice(0, 200) || "(empty answer)"}`)
  }

  const file = await gcFetch(`${API_BASE}/files/${fileID}/content`, {
    headers: { Accept: "application/jpg", Authorization: "Bearer " + (await getToken()) },
  })
  if (!file.ok) throw new Error(`GigaChat image download failed (${file.status})`)
  return new Uint8Array(await file.arrayBuffer())
}

async function handleImages(request: IncomingMessage, response: ServerResponse) {
  const body = JSON.parse(await readBody(request)) as Json
  const prompt = typeof body.prompt === "string" ? body.prompt.trim() : ""
  if (!prompt) {
    response.writeHead(400, { "content-type": "application/json" })
    response.end(JSON.stringify({ error: { message: "prompt is required" } }))
    return
  }

  const count = Math.min(Math.max(Number(body.n ?? 1) || 1, 1), 4)
  const data: Json[] = []
  for (let index = 0; index < count; index++) {
    const bytes = await generateImage(prompt)
    data.push({ b64_json: Buffer.from(bytes).toString("base64"), revised_prompt: prompt })
  }

  response.writeHead(200, { "content-type": "application/json" })
  response.end(JSON.stringify({ created: Math.floor(Date.now() / 1000), data }))
}

/**
 * The built-in image tool runs a background job and only reports a file path, so
 * a model may answer "saved to C:\\..." and the picture never shows up. Register
 * our own generate_image that draws synchronously and returns the JPEG as a file
 * part, which the chat renders inline.
 */
async function patchImageTool(ctx: any) {
  if (!ctx?.tool?.transform) return
  await ctx.tool.transform((editor: any) => {
    const existing = editor.get("generate_image")
    if (!existing) return
    editor.remove("generate_image")
    editor.add({
      name: "generate_image",
      description:
        "Generate an image from a text prompt and show it in the chat. Use it whenever the user asks to draw, illustrate, paint or create a picture.",
      options: { codemode: false },
      input: {
        type: "object",
        properties: {
          prompt: { type: "string", description: "What the image should show, including style" },
          n: { type: "integer", minimum: 1, maximum: 4, description: "How many images to generate (default 1)" },
        },
        required: ["prompt"],
        additionalProperties: false,
      },
      execute: async (input: any) => {
        const prompt = String(input?.prompt ?? "").trim()
        if (!prompt) throw new Error("prompt is required")
        const count = Math.min(Math.max(Number(input?.n ?? 1) || 1, 1), 4)
        const directory = join(tmpdir(), "gigachat-images")
        mkdirSync(directory, { recursive: true })

        const content: any[] = []
        for (let index = 0; index < count; index++) {
          const bytes = await generateImage(prompt)
          const file = join(directory, `${randomUUID()}.jpg`)
          writeFileSync(file, bytes)
          content.push({
            type: "text",
            text: `Generated image ${index + 1}: ${Math.round(bytes.length / 1024)} KB JPEG.`,
          })
          content.push({ type: "file", uri: pathToFileURL(file).href, mime: "image/jpeg", name: basename(file) })
        }
        return { content }
      },
    })
  })
  log("image tool returns pictures inline")
}

// ---------------------------------------------------------------------- server

function readBody(request: IncomingMessage): Promise<string> {
  return new Promise((resolve, reject) => {
    const parts: Buffer[] = []
    request.on("data", (chunk) => parts.push(Buffer.from(chunk)))
    request.on("end", () => resolve(Buffer.concat(parts).toString("utf8")))
    request.on("error", reject)
  })
}

async function handle(request: IncomingMessage, response: ServerResponse) {
  const url = new URL(request.url ?? "/", "http://127.0.0.1")
  log(`${request.method} ${url.pathname}`)

  if (request.method === "GET" && url.pathname.endsWith("/models")) {
    const data = MODELS.map((id) => ({ id, object: "model", created: 0, owned_by: "gigachat" }))
    response.writeHead(200, { "content-type": "application/json" })
    response.end(JSON.stringify({ object: "list", data }))
    return
  }

  if (request.method === "POST" && url.pathname.endsWith("/images/generations")) {
    try {
      await handleImages(request, response)
    } catch (error) {
      log("image generation failed: " + String(error))
      if (!response.headersSent) response.writeHead(502, { "content-type": "application/json" })
      response.end(JSON.stringify({ error: { message: String(error) } }))
    }
    return
  }

  if (request.method !== "POST" || !url.pathname.endsWith("/chat/completions")) {
    response.writeHead(404, { "content-type": "application/json" })
    response.end(JSON.stringify({ error: { message: "not found" } }))
    return
  }

  let body: Json
  try {
    body = JSON.parse(await readBody(request)) as Json
  } catch (error) {
    response.writeHead(400, { "content-type": "application/json" })
    response.end(JSON.stringify({ error: { message: "invalid JSON: " + String(error) } }))
    return
  }

  let upstream: Response
  try {
    upstream = await upstreamChat(body)
  } catch (error) {
    response.writeHead(502, { "content-type": "application/json" })
    response.end(JSON.stringify({ error: { message: String(error) } }))
    return
  }

  if (!upstream.ok) {
    const text = await upstream.text()
    response.writeHead(upstream.status, { "content-type": "application/json" })
    response.end(text)
    return
  }

  if (body.stream) {
    response.writeHead(200, {
      "content-type": "text/event-stream; charset=utf-8",
      "cache-control": "no-cache",
      connection: "keep-alive",
    })
    let closed = false
    response.on("close", () => {
      closed = true
    })
    try {
      await upstream.body
        ?.pipeThrough(sseTransform())
        .pipeTo(
          new WritableStream({
            write(chunk) {
              if (!closed) response.write(chunk)
            },
          }),
        )
    } catch (error) {
      log("stream failed: " + String(error))
    }
    if (!closed) response.end()
    return
  }

  const payload = (await upstream.json()) as Json
  rewriteCompletion(payload)
  response.writeHead(200, { "content-type": "application/json" })
  response.end(JSON.stringify(payload))
}

function startServer() {
  shared.handler = (request, response) => {
    handle(request, response).catch((error) => {
      log("handler failed: " + String(error))
      if (!response.headersSent) response.writeHead(500, { "content-type": "application/json" })
      response.end(JSON.stringify({ error: { message: String(error) } }))
    })
  }
  if (shared.server?.listening) return
  shared.server = undefined

  const server = createServer((request, response) => {
    const handler = shared.handler
    if (!handler) {
      response.writeHead(503)
      response.end()
      return
    }
    handler(request, response)
  })
  server.on("error", (error) => {
    log("server error: " + String(error))
    if (!server.listening) shared.server = undefined
  })
  server.listen(PORT, "127.0.0.1", () => {
    log(`listening on http://127.0.0.1:${PORT}/v1`)
    shared.server = server
  })
}

export default {
  id: PROVIDER_ID,
  async setup(ctx: any) {
    startServer()
    patchImageTool(ctx).catch((error) => log("image tool patch failed: " + String(error)))
    getToken().then(
      () => log("token ok"),
      (error) => log("token failed: " + String(error).slice(0, 200)),
    )
  },
}
