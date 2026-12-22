import ts from 'typescript'
import { dirname } from 'node:path'
import { keyTransform, parametersOf } from './vite-keys.mjs'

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
      if (ts.isTypeNode(n) || ts.isImportDeclaration(n)) return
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
  const wrappers = new Map(), passes = new Map(), forwards = new Set()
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
    if (call.arguments[1] && ts.isIdentifier(call.arguments[1]) && target &&
        symbol(call.arguments[1]) === symbol(target.name)) {
      if (!passes.has(helper)) passes.set(helper, { fn, handler: symbol(target.name), passed: new Set() })
      passes.get(helper).passed.add(call.arguments[1])
      continue
    }
    if (wrappers.has(helper) || !target || !ts.isIdentifier(target.name) ||
        !call.arguments[1] || !ts.isArrowFunction(call.arguments[1]) && !ts.isFunctionExpression(call.arguments[1]))
      throw new Error('Unresolved IPC payload (ambiguous event forwarding)')
    wrappers.set(helper, { fn, callback: call.arguments[1], handler: symbol(target.name), passed: new Set() })
  }
  for (const [helper, pass] of passes) if (!wrappers.has(helper)) wrappers.set(helper, pass)
  for (const helper of events.keys()) {
    const d = helper.valueDeclaration, fn = d && ts.isVariableDeclaration(d) ? d.initializer : d
    if (wrappers.has(helper) || !fn || !ts.isFunctionLike(fn) || !fn.body) continue
    const target = parametersOf(fn)[1]
    if (target && ts.isIdentifier(target.name)) wrappers.set(helper, { fn, handler: symbol(target.name) })
  }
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
  flow.verify(report)
  return {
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
