import ts from 'typescript'
import { dirname, posix } from 'node:path'
import { keyTransform, parametersOf, typeOnly } from './vite-keys.mjs'

// A solution-style tsconfig lists no files and delegates to its references.
// Prefer a project that includes the client directly over one that only imports it.
function owningProgram(root, shared) {
  const key = ts.sys.useCaseSensitiveFileNames ? name => name : name => name.toLowerCase()
  const projects = [], pending = [root], seen = new Set()
  for (const file of pending) {
    if (seen.has(key(file))) continue
    seen.add(key(file))
    const config = ts.readConfigFile(file, ts.sys.readFile)
    if (config.error) throw new Error('Cannot read IPC project configuration')
    const project = ts.parseJsonConfigFileContent(config.config, ts.sys, dirname(file))
    projects.push(project)
    for (const reference of project.projectReferences ?? []) pending.push(ts.resolveProjectReferencePath(reference))
  }
  const includes = project => project.fileNames.some(name => key(name) === key(shared))
  for (const { options, fileNames } of [...projects.filter(includes), ...projects.filter(p => !includes(p))]) {
    const program = ts.createProgram(fileNames, { ...options, noEmit: true, types: [] })
    if (program.getSourceFile(shared)) return program
  }
}

// Vite expands glob imports and template imports at build time. Undefined means
// that the pattern is dynamic and Vite leaves it to the browser.
function globPattern(node, file) {
  const text = n => ts.isStringLiteralLike(n) ? n.text : ts.isTemplateExpression(n)
    ? n.head.text + n.templateSpans.map(s => '*' + s.literal.text).join('')
    : ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.PlusToken ? text(n.left) + text(n.right) : '*'
  const pattern = text(node)
  if (/^\**$/.test(pattern)) return
  const path = pattern.startsWith('.') ? posix.join(posix.dirname(file.replaceAll('\\', '/')), pattern) : pattern.replace(/^[^/]*\//, '')
  const body = path.replace(/[.+^$|()[\]\\]/g, '\\$&').replace(/\*\*\/?|\*|\?|\{([^}]*)\}/g, (m, options) =>
    m.startsWith('**') ? '.*' : m === '*' ? '[^/]*' : m === '?' ? '[^/]' : '(?:' + options.replaceAll(',', '|') + ')')
  return new RegExp((pattern.startsWith('.') ? '^' : '(?:^|/)') + body + '$')
}

// Analyze the application's source graph once, before Vite can request a
// consumer ahead of its producer. Never resolve application code by executing it.
export function projectSymbols(shared, client, contract, schema) {
  const file = ts.findConfigFile(dirname(shared), ts.sys.fileExists)
  if (!file) return
  const program = owningProgram(file, shared)
  if (!program) return
  const owner = program.getSourceFile(shared)
  const checker = program.getTypeChecker()
  const sources = program.getSourceFiles().filter(s => !s.isDeclarationFile && !program.isSourceFileFromExternalLibrary(s))
  const uses = new Map(), edits = new Map(), errors = new Map(), entries = [], fieldAccesses = [], explicit = new Set()
  const alias = s => s && s.flags & ts.SymbolFlags.Alias ? checker.getAliasedSymbol(s) : s
  const symbol = n => alias(ts.isShorthandPropertyAssignment(n.parent) && n.parent.name === n
    ? checker.getShorthandAssignmentValueSymbol(n.parent) : checker.getSymbolAtLocation(n))
  const module = checker.getSymbolAtLocation(owner)
  if (!module) return
  const api = checker.getExportsOfModule(module)
  const backend = api.find(s => s.name === client.name)
  if (!backend) return
  const events = new Map(api.filter(s => client.events?.includes(s.name)).map(s => [s, s.name]))
  const walk = (source, fn) => {
    function visit(n) {
      if (typeOnly(n) || ts.isImportDeclaration(n)) return
      fn(n)
      ts.forEachChild(n, visit)
    }
    ts.forEachChild(source, visit)
  }
  for (const source of sources) {
    walk(source, n => {
      if (!ts.isIdentifier(n) || n.parent.name === n && !ts.isShorthandPropertyAssignment(n.parent) &&
          !ts.isExportSpecifier(n.parent) && !ts.isPropertyAccessExpression(n.parent) || ts.isBindingElement(n.parent) && n.parent.propertyName === n) return
      if (n.parent.expression === n && (ts.isPropertyAccessExpression(n.parent) || ts.isElementAccessExpression(n.parent))) {
        const spec = checker.getSymbolAtLocation(n)?.declarations?.[0]
        if (spec && ts.isImportSpecifier(spec) && (spec.propertyName ?? spec.name).text === 'fieldIds') fieldAccesses.push(n.parent)
      }
      const sym = symbol(n)
      if (!sym) return
      if (!uses.has(sym)) uses.set(sym, [])
      uses.get(sym).push(n)
      if (sym === backend || events.has(sym)) entries.push([n, sym])
    })
  }
  function report(message, node, roots) {
    for (const root of [node, ...roots]) {
      const source = (root ?? node).getSourceFile()
      const pos = node.getSourceFile() === source ? node : root
      if (!errors.has(source)) errors.set(source, { message, node: pos })
    }
  }
  const unresolved = new Error()
  function error(message, node, roots) {
    report(message, node, roots)
    throw unresolved
  }
  function change(node, text) {
    const source = node.getSourceFile()
    if (!edits.has(source)) edits.set(source, new Map())
    edits.get(source).set(node, text)
  }
  function builtin(node, type) {
    const value = checker.getTypeAtLocation(node)
    return value.getSymbol()?.name === type &&
      value.getSymbol().declarations?.some(d => program.isSourceFileDefaultLibrary(d.getSourceFile()))
  }
  const flow = keyTransform({ contract, schema, symbol, change, error, uses, sources: new Set(sources), builtin, explicit })
  const memberName = access => ts.isPropertyAccessExpression(access) ? access.name.text :
    ts.isElementAccessExpression(access) && ts.isStringLiteralLike(access.argumentExpression) ? access.argumentExpression.text : undefined
  for (const access of fieldAccesses) {
    const name = memberName(access)
    if (name && Object.hasOwn(contract.fields, name)) flow.field(access, contract.fields[name])
  }
  // A module object can hand out its functions without naming them.
  const whole = new Set()
  const moduleOf = file => checker.getSymbolAtLocation(file)
  function openModules(source) {
    const matching = node => {
      const pattern = globPattern(node, source.fileName)
      for (const s of pattern ? sources : []) if (pattern.test(s.fileName.replaceAll('\\', '/'))) whole.add(moduleOf(s))
    }
    walk(source, n => {
      if (ts.isCallExpression(n) && n.expression.kind === ts.SyntaxKind.ImportKeyword && n.arguments.length) {
        let value = n.parent
        while (ts.isAwaitExpression(value) || ts.isParenthesizedExpression(value)) value = value.parent
        if (!ts.isStringLiteralLike(n.arguments[0])) matching(n.arguments[0])
        else if (n.parent.kind !== ts.SyntaxKind.AwaitExpression || !ts.isPropertyAccessExpression(value))
          whole.add(checker.getSymbolAtLocation(n.arguments[0]))
      }
      if (ts.isCallExpression(n) && ts.isPropertyAccessExpression(n.expression) && ts.isMetaProperty(n.expression.expression) &&
          n.expression.name.text.startsWith('glob') && n.arguments.length)
        for (const p of ts.isArrayLiteralExpression(n.arguments[0]) ? n.arguments[0].elements : [n.arguments[0]]) matching(p)
      if (ts.isIdentifier(n) && !(ts.isPropertyAccessExpression(n.parent) && n.parent.expression === n)) {
        const s = symbol(n)
        if (s && s.flags & ts.SymbolFlags.ValueModule && !ts.isModuleDeclaration(n.parent) && !ts.isNamespaceExport(n.parent)) whole.add(s)
      }
    })
  }
  const exportsOf = (s, seen = new Set()) => {
    if (!s || seen.has(s)) return []
    seen.add(s)
    return checker.getExportsOfModule(s).flatMap(e => {
      const value = alias(e)
      return value && value.flags & ts.SymbolFlags.ValueModule ? [[e.name, value], ...exportsOf(value, seen)] : [[e.name, value]]
    })
  }
  const wrappers = new Map(), forwards = new Set()
  // A helper may forward the event name but project the inner payload.
  // Follow the actual handler argument rather than assuming frame === payload.
  for (const [node, sym] of entries) {
    const call = node.parent
    if (!events.has(sym) || !ts.isCallExpression(call) || call.expression !== node ||
        !call.arguments.length || !ts.isIdentifier(call.arguments[0])) continue
    const d = symbol(call.arguments[0])?.valueDeclaration
    if (!d || !ts.isParameter(d) || parametersOf(d.parent)[0] !== d) continue
    const fn = d.parent, target = parametersOf(fn)[1]
    const name = ts.isVariableDeclaration(fn.parent) ? fn.parent.name : fn.name
    if (!name || !events.has(symbol(name))) continue
    const helper = symbol(name)
    forwards.add(call)
    const arg = call.arguments[1], prior = wrappers.get(helper)
    const pass = arg && ts.isIdentifier(arg) && target && symbol(arg) === symbol(target.name)
    if (pass && prior?.target === sym && !prior.callback) prior.passed.add(arg)
    else if (prior) prior.ambiguous = call
    else wrappers.set(helper, { fn, target: sym, handler: target && ts.isIdentifier(target.name) ? symbol(target.name) : undefined,
      callback: pass ? undefined : arg, passed: new Set(pass ? [arg] : []),
      ambiguous: !target || !ts.isIdentifier(target.name) || !pass && !(arg && (ts.isArrowFunction(arg) || ts.isFunctionExpression(arg))) ? call : undefined })
  }
  for (const helper of events.keys()) {
    const d = helper.valueDeclaration, fn = d && ts.isVariableDeclaration(d) ? d.initializer : d
    if (wrappers.has(helper) || !fn || !ts.isFunctionLike(fn) || !fn.body) continue
    const target = parametersOf(fn)[1]
    if (target && ts.isIdentifier(target.name)) wrappers.set(helper, { fn, handler: symbol(target.name) })
  }
  for (const link of wrappers.values()) link.next = wrappers.get(link.target)
  const origins = new Map(), participants = new Set()
  for (const [node, sym] of entries) {
    participants.add(node.getSourceFile())
    const access = node.parent
    const name = memberName(access)
    if (sym === backend && name && Object.hasOwn(contract.commands, name))
      origins.set(access, () => flow.command(access, contract.commands[name], false))
    if (events.has(sym) && ts.isCallExpression(access) && access.expression === node) {
      const arg = access.arguments[0]
      const decl = arg && ts.isIdentifier(arg) ? symbol(arg)?.valueDeclaration : undefined
      const init = decl && ts.isVariableDeclaration(decl) && decl.parent.flags & ts.NodeFlags.Const ? decl.initializer : arg
      let key = init && ts.isStringLiteralLike(init) ? init.text : undefined
      if (arg && (ts.isPropertyAccessExpression(arg) || ts.isElementAccessExpression(arg)) && ts.isIdentifier(arg.expression)) {
        const spec = checker.getSymbolAtLocation(arg.expression)?.declarations?.[0]
        if (spec && ts.isImportSpecifier(spec) && (spec.propertyName ?? spec.name).text === 'eventIds')
          key = memberName(arg)
      }
      if (key && Object.hasOwn(contract.events, key))
        origins.set(access, () => flow.event(access, contract.events[key], wrappers.get(sym)))
    }
  }
  function analyze(fn) {
    try { fn() } catch (e) { if (e !== unresolved) throw e }
  }
  for (const add of origins.values()) {
    analyze(add)
    analyze(() => flow.finish(undefined, analyze))
  }
  const tracked = flow.verify(report, analyze)
  for (const source of sources) openModules(source)
  for (const target of whole)
    for (const [, value] of exportsOf(target))
      if (tracked.has(value)) report('Unresolved IPC payload (function also reachable through a whole-module import). Import it by name.', tracked.get(value), [])
  return {
    // Files that the program does not contain cannot be checked. Name the
    // exports of a module that they must not use.
    has: id => program.getSourceFile(id) !== undefined,
    exposed(id) {
      const target = program.getSourceFile(id)
      return new Set(target ? exportsOf(moduleOf(target)).filter(([, value]) => tracked.has(value) || value === backend || events.has(value)).map(([name]) => name) : [])
    },
    unit(id, code) {
      const source = program.getSourceFile(id)
      if (!source) return
      const involved = edits.has(source) || errors.has(source) || source === owner || participants.has(source) || [...explicit].some(n => n.getSourceFile() === source)
      if (source.text !== code) {
        if (involved) throw new Error('Unresolved IPC payload (source changed before IPC transform): ' + id)
        return
      }
      return { source, checker, origins, forwards, builtin, explicit: [...explicit].filter(n => n.getSourceFile() === source),
        edits: edits.get(source), error: errors.get(source) }
    }
  }
}
