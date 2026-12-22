import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import ts from 'typescript'
import { globMatcher, moduleLoads, projectSymbols } from './vite-project.mjs'
import { keyTransform, parametersOf, typeOnly } from './vite-keys.mjs'

const sha = bytes => createHash('sha256').update(bytes).digest('hex')
const pathOf = id => id.split('?')[0].replaceAll('\\', '/')
const components = /\.(vue|svelte|astro|mdx?|marko|html)$/
const tables = { endpoints: 'commands', createCommands: 'commands', commandIds: 'commands', fieldIds: 'fields', eventIds: 'events' }

// Each descriptor is an independent Rollup export. Never materialize the original
// command table, even when a caller needs only one of hundreds of commands.
function runtime(contract, schema) {
  const lines = [
    'export const contractFingerprint = ' + JSON.stringify(contract.fingerprint),
    "export function requireContract(value) { if (value !== contractFingerprint) throw new Error('IPC contract mismatch. Reload the application.') }"
  ]
  for (const { id, kind } of schema.endpoints) {
    const suffix = id.replaceAll('-', '$')
    const descriptor = kind === 'invoke' ? { id } : { id, kind }
    lines.push('export const d' + suffix + ' = /* @__PURE__ */ Object.freeze(' + JSON.stringify(descriptor) + ')')
    lines.push('export const c' + suffix + ' = client => (...args) => client.' + kind + '(d' + suffix + ', ...args)')
  }
  return lines.join('\n')
}

// For build-time validator generation only. The catalog contains private names.
export function readIpcContract(input) {
  const file = resolve(input)
  const contract = JSON.parse(readFileSync(file, 'utf8'))
  const source = readFileSync(resolve(dirname(file), 'endpoints.schema.json'), 'utf8')
  const schema = JSON.parse(source)
  if (contract.version === 2) {
    if (!contract.opaque || !contract.logicalKeys ||
        sha('ipc-v1\n' + JSON.stringify(contract.logicalKeys)) !== schema['x-netwiv-key-map'])
      throw new Error('Inconsistent IPC key map')
    const requests = new Map(schema.endpoints.map(e => [e.id, e.request]))
    for (const [command, args] of Object.entries(contract.arguments)) {
      const request = requests.get(contract.commands[command])
      if (!request?.properties || Object.keys(args).length !== Object.keys(request.properties).length ||
          Object.entries(args).some(([name, id]) => !Object.hasOwn(request.properties, id) || contract.logicalKeys[id] !== name))
        throw new Error('Inconsistent IPC argument map')
    }
  } else if (contract.version !== 1 || Object.hasOwn(schema, 'x-netwiv-key-map')) {
    throw new Error('Unsupported IPC contract version')
  }
  if (sha('ipc-v1\n' + source) !== contract.fingerprint ||
      sha('ipc-v1\n' + readFileSync(resolve(dirname(file), 'endpoints.ts'), 'utf8')) !== contract.moduleHash)
    throw new Error('Inconsistent IPC contract inputs')
  return { contract, schema }
}

// Reject literal mapping tables before fingerprinting. A logical name alone
// (for instance a storage key) is not a leak. The CLI also checks final assets.
function hasKeyMap(source, keys) {
  const text = typeof source === 'string' ? source : new TextDecoder().decode(source)
  const pair = /(?:^|[,{\[])\s*(?:["'\x60]([^"'\x60\n]+)["'\x60]|([\w$-]+))\s*[:,]\s*["'\x60]([^"'\x60\n]+)["'\x60]/g
  for (const [, quoted, bare, right] of text.matchAll(pair)) {
    const left = quoted ?? bare
    if (keys[left] === right || keys[right] === left) return true
  }
  return false
}

export function netwivIpc({ contract: input, sharedClient }) {
  const shared = sharedClient && pathOf(resolve(sharedClient.module))
  const helpers = new Set(sharedClient?.events ?? [])
  const isShared = id => shared && pathOf(id) === shared
  const file = resolve(input)
  const module = pathOf(resolve(dirname(file), 'endpoints.ts'))
  const schemaPath = resolve(dirname(file), 'endpoints.schema.json')
  let contract, schema, seen, sharedSeen, project
  return {
    name: 'netwiv-ipc', enforce: 'pre', apply: 'build',
    buildStart() {
      seen = sharedSeen = false
      this.addWatchFile(file)
      this.addWatchFile(schemaPath)
      this.addWatchFile(module)
      const inputs = readIpcContract(file)
      contract = inputs.contract
      schema = inputs.schema
      project = contract.version === 2 && shared ? projectSymbols(shared, sharedClient, contract, schema) : null
    },
    shouldTransformCachedModule() { return true },
    async transform(code, id) {
      // TypeScript drops a byte order mark, and every edit counts from its text.
      code = code.replace(/^\uFEFF/, '')
      if (pathOf(id) === module) {
        if (id.includes('?')) this.error('Unsupported IPC module loader')
        seen = true
        return contract.opaque ? runtime(contract, schema) : null
      }
      // Do not recursively resolve third-party modules through Rollup's
      // CommonJS loader. It can wait for its own transform in cyclic packages.
      if (!contract.opaque || pathOf(id).includes('/node_modules/')) return
      // Neither the project nor this plugin can read these files. Using a
      // rewritten function there would mix logical names and wire keys.
      const blocked = (path, names, position) => {
        const hidden = project?.exposed(path) ?? new Set(isShared(path) ? [sharedClient.name, ...helpers] : [])
        const used = names ? names.filter(name => hidden.has(name)) : [...hidden]
        if (used.length) this.error('Unresolved IPC reference (' + used.join(', ') + '). ' + pathOf(id).split('/').pop() +
          ' is not part of the TypeScript project that is checked for IPC payloads. Move the call into a project module and import its result.', position)
      }
      const same = (a, b) => ts.sys.useCaseSensitiveFileNames ? a === b : a.toLowerCase() === b.toLowerCase()
      const outside = async (specifier, names, position, known) => {
        const target = await this.resolve(specifier, id, { skipSelf: true })
        const path = target && pathOf(target.id)
        if (!path || path === pathOf(id) || known && same(pathOf(known), path)) return
        blocked(path, names, position)
        if (known) blocked(pathOf(known), names, position)
      }
      const importNames = node => {
        if (ts.isImportDeclaration(node) && !node.importClause) return []
        const named = node.importClause?.namedBindings ?? node.exportClause
        const list = named && (ts.isNamedImports(named) || ts.isNamedExports(named))
          ? named.elements.filter(e => !e.isTypeOnly).map(e => (e.propertyName ?? e.name).text) : named || !node.importClause ? null : []
        return list && node.importClause?.name ? [...list, 'default'] : list
      }
      // Loads that TypeScript resolved to the same file were compared with the
      // project already. All others are checked against what they can read.
      const checkLoads = async (source, covered, seen = new Set()) => {
        for (const { node, args, names: listed, reads, glob } of moduleLoads(source, covered === undefined)) {
          const names = listed && (covered ? listed : [...listed, ...reads.map(name => name.text)])
          const position = covered === undefined ? undefined : node.getStart(source)
          if (!glob && args.length === 1 && ts.isStringLiteralLike(args[0]))
            seen.add(args[0].text), await outside(args[0].text, names, position, covered ? project?.target(args[0]) : undefined)
          else if (!covered) for (const path of project?.matching(globMatcher(args, pathOf(id))) ?? []) blocked(pathOf(path), names, position)
        }
      }
      if (components.test(pathOf(id))) {
        const blocks = [...code.matchAll(/<script\b((?:"[^"]*"|'[^']*'|[^'">])*)>([\s\S]*?)<\/script\s*>/gi)].map(m => [m[2], /\blang\s*=\s*["']?[jt]sx/.test(m[1])])
        const header = /^\s*---\r?\n([\s\S]*?)\r?\n---/.exec(code)
        if (header) blocks.push([header[1], false])
        if (!blocks.length) blocks.push([code, /\.mdx?$/.test(pathOf(id)) || /\blang[.=][jt]sx/.test(id)])
        // Each block is its own module text. Reading TypeScript as TSX would
        // take <T>(value) for markup and swallow the imports after it.
        const seen = new Set(), loaded = new Set()
        for (const [script, jsx] of blocks) {
          const parsed = ts.createSourceFile('component.tsx', script, ts.ScriptTarget.Latest, true, jsx ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
          for (const node of parsed.statements)
            if ((ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) && node.moduleSpecifier) {
              seen.add(node.moduleSpecifier.text)
              if (!node.isTypeOnly && !node.importClause?.isTypeOnly) await outside(node.moduleSpecifier.text, importNames(node))
            }
          await checkLoads(parsed, undefined, loaded)
        }
        // Markup can load modules too, and Markdown keeps imports between text.
        const text = code.replace(/<!--[\s\S]*?-->|\/\*[\s\S]*?\*\/|(?<![:'"\x60])\/\/[^\n]*/g, ' ')
        for (const [, , specifier] of text.matchAll(/\bimport\s*\(\s*(['"\x60])([^'"\x60$]+)\1/g)) if (!loaded.has(specifier)) await outside(specifier, null)
        for (const [, clause, , specifier] of text.matchAll(/^\s*(?:import|export)\b(?!\s+type\b)([^'"]*?)\bfrom\s*(['"])(.+?)\2/gm)) {
          if (seen.has(specifier)) continue
          const list = /^\s*\{([^}]*)\}\s*$/.exec(clause)
          await outside(specifier, list && list[1].split(',').map(s => s.trim()).filter(s => s && !s.startsWith('type ')).map(s => s.split(/\s+as\s+/)[0]))
        }
        return
      }
      if (!/\.[cm]?[jt]sx?$/.test(pathOf(id))) return
      const owner = isShared(id)
      const unit = project?.unit(pathOf(id), code)
      if (!unit?.edits && !unit?.error && !code.includes('import') && !code.includes('export')) return
      const source = unit?.source ?? ts.createSourceFile(pathOf(id), code, ts.ScriptTarget.Latest, true)
      const fail = node => this.error('Unresolved IPC reference ' + node.getText(source).slice(0, 80) +
        '. Use a named import and a static generated IPC member. Dynamic access, forwarding and enumeration are unsupported.', node.getStart(source))
      const dynamic = []
      const findDynamic = node => {
        if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword &&
            node.arguments.length && ts.isStringLiteralLike(node.arguments[0])) dynamic.push(node)
        ts.forEachChild(node, findDynamic)
      }
      findDynamic(source)
      // A file that another plugin changed first no longer matches the analysis.
      const covered = Boolean(project && unit && project.has(pathOf(id)))
      if (project) await checkLoads(source, covered)
      for (const node of dynamic) {
        const target = await this.resolve(node.arguments[0].text, id, { skipSelf: true })
        if (target && (pathOf(target.id) === module || isShared(target.id))) fail(node)
      }
      const imports = [], sharedImports = []
      for (const node of source.statements) {
        if (!ts.isImportDeclaration(node) && !ts.isExportDeclaration(node) || !node.moduleSpecifier) continue
        if (project && !node.isTypeOnly && !node.importClause?.isTypeOnly)
          await outside(node.moduleSpecifier.text, importNames(node), node.getStart(source), covered ? project.target(node.moduleSpecifier) : undefined)
        const target = await this.resolve(node.moduleSpecifier.text, id, { skipSelf: true })
        if (!target || pathOf(target.id) !== module && !isShared(target.id)) continue
        if (node.isTypeOnly || node.importClause?.isTypeOnly) continue
        if (target.id.includes('?') || !ts.isImportDeclaration(node) || node.importClause?.name ||
            !node.importClause?.namedBindings || !ts.isNamedImports(node.importClause.namedBindings)) fail(node)
        if (isShared(target.id)) sharedImports.push(node)
        else imports.push(node)
      }
      if (unit?.error) this.error(unit.error.message, unit.error.node.getStart(source))
      if (!imports.length && !sharedImports.length && !owner && !unit?.edits && !unit?.explicit.length) return
      // Use lexical symbols, not spelling. A shadowing parameter with an
      // identical name must never be rewritten.
      const opts = { noLib: true, noResolve: true, allowJs: true, target: ts.ScriptTarget.Latest }
      const host = ts.createCompilerHost(opts)
      host.getSourceFile = name => name === source.fileName ? source : undefined
      const checker = unit?.checker ?? ts.createProgram([source.fileName], opts, host).getTypeChecker()
      const symbol = node => ts.isShorthandPropertyAssignment(node.parent)
        ? checker.getShorthandAssignmentValueSymbol(node.parent)
        : ts.isExportSpecifier(node.parent) ? checker.getExportSpecifierLocalTargetSymbol(node.parent)
        : checker.getSymbolAtLocation(node)
      const bindings = new Map(), changes = [], needed = new Map()
      const change = (node, text) => changes.push([node.getStart(source), node.end, text])
      if (unit?.edits) for (const [node, value] of unit.edits) change(node, value)
      const payload = contract.version !== 2 ? null : keyTransform({ contract, schema, symbol, change, builtin: unit?.builtin,
        error: (message, node) => this.error(message, node.getStart(source)) })
      for (const node of imports) {
        const keep = []
        for (const spec of node.importClause.namedBindings.elements) {
          const key = (spec.propertyName ?? spec.name).text
          if (spec.isTypeOnly || !Object.hasOwn(tables, key)) keep.push(spec.getText(source))
          else bindings.set(symbol(spec.name), { key })
        }
        change(node, keep.length ? 'import {' + keep.join(',') + '} from ' + node.moduleSpecifier.getText(source) + ';' : '')
      }
      for (const node of sharedImports) {
        for (const spec of node.importClause.namedBindings.elements) {
          if (spec.isTypeOnly) continue
          const key = (spec.propertyName ?? spec.name).text
          if (key === sharedClient.name) bindings.set(symbol(spec.name), { key: 'createCommands', client: spec.name.text })
          if (helpers.has(key)) bindings.set(symbol(spec.name), { key: 'event' })
        }
      }
      if (unit) {
        for (const access of unit.explicit)
          if (bindings.get(symbol(access.expression))?.key !== 'fieldIds') fail(access)
      }
      const exported = node => node.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)
      let clientFound = false
      const forwardedEvents = new Set()
      if (owner && helpers.size) {
        const functions = new Map()
        for (const statement of source.statements.filter(exported)) {
          if (ts.isFunctionDeclaration(statement) && statement.body && statement.name)
            functions.set(statement.name.text, [statement.name, statement])
          if (ts.isVariableStatement(statement) && statement.declarationList.flags & ts.NodeFlags.Const)
            for (const { name, initializer } of statement.declarationList.declarations)
              if (ts.isIdentifier(name) && initializer && (ts.isArrowFunction(initializer) || ts.isFunctionExpression(initializer)))
                functions.set(name.text, [name, initializer])
        }
        for (const key of helpers) {
          const [name, fn] = functions.get(key) ?? []
          const parameter = fn && parametersOf(fn)[0]
          if (!parameter || !ts.isIdentifier(parameter.name) || key === sharedClient.name)
            this.error('Invalid shared client event export: ' + key)
          bindings.set(symbol(name), { key: 'event' })
          forwardedEvents.add(symbol(parameter.name))
        }
      }
      let prefix = '__ipc_'
      while (code.includes(prefix)) prefix += '_'
      function member(node, key, client) {
        const access = node.parent
        if (client && ts.isCallExpression(access) && access.arguments[0] === node && access.arguments.length === 2 &&
            ts.isPropertyAccessExpression(access.expression) && access.expression.name.text === 'hasOwn' &&
            ts.isIdentifier(access.expression.expression) && access.expression.expression.text === 'Object' &&
            (!symbol(access.expression.expression) || unit?.builtin(access.expression.expression, 'ObjectConstructor')) && ts.isStringLiteralLike(access.arguments[1])) {
          change(access, String(Object.hasOwn(contract.commands, access.arguments[1].text)))
          return
        }
        if (access.expression !== node || access.questionDotToken) fail(node)
        const name = ts.isPropertyAccessExpression(access) ? access.name.text :
          ts.isElementAccessExpression(access) && ts.isStringLiteralLike(access.argumentExpression) ? access.argumentExpression.text : null
        const table = contract[tables[key]]
        if (!name || !Object.hasOwn(table, name)) fail(access)
        const wire = table[name]
        if (key === 'fieldIds') payload?.field(access, wire)
        if (key === 'eventIds' && ts.isCallExpression(access.parent) && access.parent.arguments[0] === access && !unit?.origins.has(access.parent))
          payload?.event(access.parent, wire)
        if (key.endsWith('Ids')) return change(access, JSON.stringify(wire))
        if (!unit?.origins.has(access)) payload?.command(access, wire, !client)
        const token = (client ? 'c' : 'd') + wire.replaceAll('-', '$')
        needed.set(token, prefix + token)
        change(access, prefix + token + (client ? '(' + client + ')' : ''))
      }
      const visit = fn => {
        const walk = node => {
          if (typeOnly(node)) return
          fn(node)
          ts.forEachChild(node, walk)
        }
        ts.forEachChild(source, walk)
      }
      visit(node => {
        if (!ts.isIdentifier(node) || ts.isImportSpecifier(node.parent)) return
        const binding = bindings.get(symbol(node))
        if (binding?.key !== 'createCommands' || binding.client) return
        const call = node.parent
        if (!ts.isCallExpression(call) || call.expression !== node || call.arguments.length !== 1 || ts.isSpreadElement(call.arguments[0])) fail(node)
        let initializer = call
        while (ts.isAsExpression(initializer.parent) || ts.isSatisfiesExpression(initializer.parent) ||
               ts.isParenthesizedExpression(initializer.parent)) initializer = initializer.parent
        const declaration = initializer.parent
        const arg = call.arguments[0]
        if (ts.isVariableDeclaration(declaration) && declaration.initializer === initializer) {
          if (!ts.isIdentifier(declaration.name) || !(declaration.parent.flags & ts.NodeFlags.Const)) fail(call)
          if (exported(declaration.parent.parent)) {
            if (!owner || declaration.parent.parent.parent !== source || declaration.name.text !== sharedClient.name) fail(call)
            clientFound = true
          }
          bindings.set(symbol(declaration.name), { key: binding.key, client: declaration.name.text })
          changes.push([call.getStart(source), arg.getStart(source), '('], [arg.end, call.end, ')'])
        } else member(call, binding.key, arg.getText(source))
      })
      if (owner) {
        if (!clientFound || id.includes('?')) this.error('Expected shared client export const ' + sharedClient.name + ' = createCommands(client)')
        sharedSeen = true
      }
      visit(node => {
        if (!ts.isIdentifier(node) || ts.isImportSpecifier(node.parent) ||
            (ts.isVariableDeclaration(node.parent) || ts.isFunctionDeclaration(node.parent)) && node.parent.name === node) return
        if (ts.isExportSpecifier(node.parent) && bindings.has(checker.getExportSpecifierLocalTargetSymbol(node.parent))) fail(node)
        const binding = bindings.get(symbol(node))
        if (binding?.key === 'event') {
          const call = node.parent
          if (!ts.isCallExpression(call) || call.expression !== node || call.questionDotToken) fail(node)
          const name = call.arguments[0]
          if (!name) fail(node)
          if (ts.isIdentifier(name) && forwardedEvents.has(symbol(name))) {
            if (payload && !unit?.forwards.has(call)) fail(name)
            return
          }
          if ((ts.isPropertyAccessExpression(name) || ts.isElementAccessExpression(name)) &&
              ts.isIdentifier(name.expression) && bindings.get(symbol(name.expression))?.key === 'eventIds') return
          const declaration = ts.isIdentifier(name) && symbol(name)?.valueDeclaration
          const value = declaration && ts.isVariableDeclaration(declaration) && declaration.parent.flags & ts.NodeFlags.Const
            ? declaration.initializer : name
          if (!value || !ts.isStringLiteralLike(value) || !Object.hasOwn(contract.events, value.text)) fail(name)
          if (!unit?.origins.has(call)) payload?.event(call, contract.events[value.text])
          change(name, JSON.stringify(contract.events[value.text]))
        } else if (binding && (binding.key !== 'createCommands' || binding.client)) member(node, binding.key, binding.client)
      })
      payload?.finish(visit)
      payload?.verify()
      let last = code.length
      for (const [start, end, value] of changes.sort((a, b) => b[0] - a[0])) {
        if (end > last) this.error('Nested IPC references require separate declarations', start)
        code = code.slice(0, start) + value + code.slice(end)
        last = start
      }
      if (needed.size) code = 'import {' + [...needed].map(([key, local]) => key + ' as ' + local).join(',') + '} from ' +
        (imports[0]?.moduleSpecifier.getText(source) ?? JSON.stringify(module)) + ';\n' + code
      else if (imports.length) code = 'import ' + imports[0].moduleSpecifier.getText(source) + ';\n' + code
      return { code, map: null }
    },
    generateBundle: {
      order: 'post',
      handler(options, bundle) {
        if (!contract.opaque) return
        if (shared && !sharedSeen) this.error('Configured shared client module was not transformed')
        if (!seen || options.sourcemap) this.error('Opaque builds require the generated module and disabled source maps')
        const files = Object.create(null)
        for (const item of Object.values(bundle)) {
          if (item.type === 'chunk' && item.dynamicImports.some(key => {
            const id = bundle[key]?.facadeModuleId
            return id && (pathOf(id) === module || isShared(id))
          }))
            this.error('Dynamic IPC imports are unsupported')
          if (contract.version === 2 && (item.type === 'chunk' || /\.(?:html?|[cm]?js|json)$/i.test(item.fileName)) &&
              hasKeyMap(item.type === 'chunk' ? item.code : item.source, contract.logicalKeys))
            this.error('IPC key map in output: ' + item.fileName)
          if (item.type === 'chunk' || /\.(?:html?|[cm]?js)$/i.test(item.fileName))
            files[item.fileName] = sha(item.type === 'chunk' ? item.code : item.source)
        }
        this.emitFile({ type: 'asset', fileName: 'ipc.fingerprint', source: JSON.stringify({ fingerprint: contract.fingerprint, files }) })
      }
    }
  }
}
