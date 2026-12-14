import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import ts from 'typescript'

const sha = bytes => createHash('sha256').update(bytes).digest('hex')
const pathOf = id => id.split('?')[0].replaceAll('\\', '/')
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

export function netwivIpc({ contract: input }) {
  const file = resolve(input)
  const module = pathOf(resolve(dirname(file), 'endpoints.ts'))
  const schemaPath = resolve(dirname(file), 'endpoints.schema.json')
  let contract, schema, seen
  return {
    name: 'netwiv-ipc', enforce: 'pre', apply: 'build',
    buildStart() {
      seen = false
      this.addWatchFile(file)
      this.addWatchFile(schemaPath)
      contract = JSON.parse(readFileSync(file, 'utf8'))
      const source = readFileSync(schemaPath, 'utf8')
      schema = JSON.parse(source)
      if (contract.version !== 1 || sha('ipc-v1\n' + source) !== contract.fingerprint ||
          sha('ipc-v1\n' + readFileSync(module, 'utf8')) !== contract.moduleHash)
        this.error('Inconsistent IPC contract inputs')
    },
    shouldTransformCachedModule() { return true },
    async transform(code, id) {
      if (pathOf(id) === module) {
        if (id.includes('?')) this.error('Unsupported IPC module loader')
        seen = true
        return contract.opaque ? runtime(contract, schema) : null
      }
      // Do not recursively resolve third-party modules through Rollup's
      // CommonJS loader. It can wait for its own transform in cyclic packages.
      if (!contract.opaque || pathOf(id).includes('/node_modules/') || !/\.[cm]?[jt]sx?$/.test(pathOf(id)) || !code.includes('import') && !code.includes('export')) return
      const source = ts.createSourceFile(pathOf(id), code, ts.ScriptTarget.Latest, true)
      const fail = node => this.error('Use a named import and a static generated IPC member. Dynamic access, forwarding and enumeration are unsupported.', node.getStart(source))
      const dynamic = []
      const findDynamic = node => {
        if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword &&
            node.arguments.length && ts.isStringLiteralLike(node.arguments[0])) dynamic.push(node)
        ts.forEachChild(node, findDynamic)
      }
      findDynamic(source)
      for (const node of dynamic) {
        const target = await this.resolve(node.arguments[0].text, id, { skipSelf: true })
        if (target && pathOf(target.id) === module) fail(node)
      }
      const imports = []
      for (const node of source.statements) {
        if (!ts.isImportDeclaration(node) && !ts.isExportDeclaration(node) || !node.moduleSpecifier) continue
        const target = await this.resolve(node.moduleSpecifier.text, id, { skipSelf: true })
        if (!target || pathOf(target.id) !== module) continue
        if (!ts.isImportDeclaration(node) || node.importClause?.name || !node.importClause?.namedBindings ||
            !ts.isNamedImports(node.importClause.namedBindings)) fail(node)
        if (!node.importClause.isTypeOnly) imports.push(node)
      }
      if (!imports.length) return
      // Use lexical symbols, not spelling. A shadowing parameter with an
      // identical name must never be rewritten.
      const opts = { noLib: true, noResolve: true, allowJs: true, target: ts.ScriptTarget.Latest }
      const host = ts.createCompilerHost(opts)
      host.getSourceFile = name => name === source.fileName ? source : undefined
      const checker = ts.createProgram([source.fileName], opts, host).getTypeChecker()
      const symbol = node => ts.isShorthandPropertyAssignment(node.parent)
        ? checker.getShorthandAssignmentValueSymbol(node.parent) : checker.getSymbolAtLocation(node)
      const bindings = new Map(), changes = [], needed = new Map()
      const change = (node, text) => changes.push([node.getStart(source), node.end, text])
      for (const node of imports) {
        const keep = []
        for (const spec of node.importClause.namedBindings.elements) {
          const key = (spec.propertyName ?? spec.name).text
          if (spec.isTypeOnly || !Object.hasOwn(tables, key)) keep.push(spec.getText(source))
          else bindings.set(symbol(spec.name), { key })
        }
        change(node, keep.length ? 'import {' + keep.join(',') + '} from ' + node.moduleSpecifier.getText(source) + ';' : '')
      }
      let prefix = '__ipc_'
      while (code.includes(prefix)) prefix += '_'
      function member(node, key, client) {
        const access = node.parent
        if (access.expression !== node || access.questionDotToken) fail(node)
        const name = ts.isPropertyAccessExpression(access) ? access.name.text :
          ts.isElementAccessExpression(access) && ts.isStringLiteralLike(access.argumentExpression) ? access.argumentExpression.text : null
        const table = contract[tables[key]]
        if (!name || !Object.hasOwn(table, name)) fail(node)
        const wire = table[name]
        if (key.endsWith('Ids')) return change(access, JSON.stringify(wire))
        const token = (client ? 'c' : 'd') + wire.replaceAll('-', '$')
        needed.set(token, prefix + token)
        change(access, prefix + token + (client ? '(' + client + ')' : ''))
      }
      const visit = fn => {
        const walk = node => { fn(node); ts.forEachChild(node, walk) }
        ts.forEachChild(source, walk)
      }
      visit(node => {
        if (!ts.isIdentifier(node) || ts.isImportSpecifier(node.parent)) return
        const binding = bindings.get(symbol(node))
        if (binding?.key !== 'createCommands' || binding.client) return
        const call = node.parent
        if (!ts.isCallExpression(call) || call.expression !== node || call.arguments.length !== 1 || ts.isSpreadElement(call.arguments[0])) fail(node)
        const declaration = call.parent
        const arg = call.arguments[0]
        if (ts.isVariableDeclaration(declaration) && declaration.initializer === call) {
          if (!ts.isIdentifier(declaration.name) || !(declaration.parent.flags & ts.NodeFlags.Const) ||
              declaration.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)) fail(call)
          bindings.set(symbol(declaration.name), { key: binding.key, client: declaration.name.text })
          change(call, '(' + arg.getText(source) + ')')
        } else member(call, binding.key, arg.getText(source))
      })
      visit(node => {
        if (!ts.isIdentifier(node) || ts.isImportSpecifier(node.parent) ||
            ts.isVariableDeclaration(node.parent) && node.parent.name === node) return
        if (ts.isExportSpecifier(node.parent) && bindings.has(checker.getExportSpecifierLocalTargetSymbol(node.parent))) fail(node)
        const binding = bindings.get(symbol(node))
        if (binding && (binding.key !== 'createCommands' || binding.client)) member(node, binding.key, binding.client)
      })
      let last = code.length
      for (const [start, end, value] of changes.sort((a, b) => b[0] - a[0])) {
        if (end > last) this.error('Nested IPC references require separate declarations', start)
        code = code.slice(0, start) + value + code.slice(end)
        last = start
      }
      if (needed.size) code = 'import {' + [...needed].map(([key, local]) => key + ' as ' + local).join(',') + '} from ' +
        imports[0].moduleSpecifier.getText(source) + ';\n' + code
      else code = 'import ' + imports[0].moduleSpecifier.getText(source) + ';\n' + code
      return { code, map: null }
    },
    generateBundle: {
      order: 'post',
      handler(options, bundle) {
        if (!contract.opaque) return
        if (!seen || options.sourcemap) this.error('Opaque builds require the generated module and disabled source maps')
        const files = Object.create(null)
        for (const item of Object.values(bundle)) {
          if (item.type === 'chunk' && item.dynamicImports.some(key => bundle[key]?.facadeModuleId && pathOf(bundle[key].facadeModuleId) === module))
            this.error('Dynamic IPC imports are unsupported')
          if (item.type === 'chunk' || /\.(?:html?|[cm]?js)$/i.test(item.fileName))
            files[item.fileName] = sha(item.type === 'chunk' ? item.code : item.source)
        }
        this.emitFile({ type: 'asset', fileName: 'ipc.fingerprint', source: JSON.stringify({ fingerprint: contract.fingerprint, files }) })
      }
    }
  }
}
