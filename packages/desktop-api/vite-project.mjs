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

const bare = n => ts.isParenthesizedExpression(n) || ts.isAsExpression(n) || ts.isSatisfiesExpression(n) ||
  ts.isNonNullExpression(n) || ts.isTypeAssertionExpression(n) ? bare(n.expression) : n

// Test files are part of the TypeScript project but never of the bundle. If one
// is bundled anyway, it counts as a file outside the project.
const testFile = /(?:\.(?:test|spec|stories)\.[cm]?[jt]sx?|\/__(?:tests|mocks)__\/.*)$/

// Every place that loads a module by an expression: import() and import.meta.glob.
// Markup can read the variables of a component script.
export function moduleLoads(source, component = false) {
  const loads = []
  const visit = n => {
    if (ts.isCallExpression(n) && n.arguments.length) {
      if (n.expression.kind === ts.SyntaxKind.ImportKeyword) loads.push({ node: n, args: [n.arguments[0]], ...importedNames(n, component) })
      const callee = bare(n.expression)
      if (ts.isPropertyAccessExpression(callee) && callee.name.text.startsWith('glob') && ts.isMetaProperty(bare(callee.expression))) {
        const list = bare(n.arguments[0])
        loads.push({ node: n, glob: true, args: ts.isArrayLiteralExpression(list) ? [...list.elements] : [list], names: null, reads: [] })
      }
    }
    ts.forEachChild(n, visit)
  }
  ts.forEachChild(source, visit)
  return loads.map(load => ({ ...load, args: load.args.flatMap(function split(n) {
    n = bare(n)
    return ts.isConditionalExpression(n) ? [...split(n.whenTrue), ...split(n.whenFalse)] : [n]
  }) }))
}

// The exports that the result of import() is read by. Null means any of them.
// Reads are property accesses. Inside the project they usually resolve to the
// export and are checked as its uses.
function importedNames(call, component) {
  const none = { names: [], reads: [] }, any = { names: null, reads: [] }
  function binding(name, scope) {
    if (ts.isObjectBindingPattern(name)) return name.elements.every(e => !e.dotDotDotToken && !(e.propertyName && ts.isComputedPropertyName(e.propertyName)))
      ? { names: name.elements.map(e => (e.propertyName ?? e.name).text), reads: [] } : any
    if (!ts.isIdentifier(name)) return any
    const reads = []
    const visit = n => {
      if (ts.isIdentifier(n) && n !== name && n.text === name.text && !(ts.isPropertyAccessExpression(n.parent) && n.parent.name === n) &&
          !(ts.isPropertyAssignment(n.parent) && n.parent.name === n)) {
        if (!ts.isPropertyAccessExpression(n.parent)) return true
        reads.push(n.parent.name)
      }
      return ts.forEachChild(n, visit)
    }
    return visit(scope) ? any : { names: [], reads }
  }
  let value = call
  while (ts.isAwaitExpression(value.parent) || bare(value.parent) !== value.parent) value = value.parent
  const p = value.parent
  if (ts.isExpressionStatement(p) || ts.isVoidExpression(p)) return none
  if (value === call) {
    const then = ts.isPropertyAccessExpression(p) && p.name.text === 'then' && ts.isCallExpression(p.parent) ? p.parent.arguments[0] : undefined
    if (then && ts.isArrowFunction(then) && then.parameters.length === 1) return binding(then.parameters[0].name, then)
    // These framework helpers read the default export of the module only.
    const loader = ts.isArrowFunction(p) && ts.isCallExpression(p.parent) && p.parent.arguments[0] === p ? p.parent.expression : undefined
    const name = loader && (ts.isPropertyAccessExpression(loader) ? loader.name.text : ts.isIdentifier(loader) ? loader.text : '')
    const root = loader && ts.isPropertyAccessExpression(loader) ? loader.expression.getText() : name
    const framework = ['lazy', 'defineAsyncComponent'].includes(name) && call.getSourceFile().statements.some(s => ts.isImportDeclaration(s) &&
      ['react', 'preact/compat', 'solid-js', 'vue'].includes(s.moduleSpecifier.text) && new RegExp('\\b' + root + '\\b').test(s.importClause?.getText() ?? ''))
    return framework ? { names: ['default'], reads: [] } : any
  }
  if (ts.isPropertyAccessExpression(p) && p.expression === value) return { names: [], reads: [p.name] }
  const visible = ts.isVariableDeclaration(p) && ts.isIdentifier(p.name) && (component || p.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword))
  return !visible && ts.isVariableDeclaration(p) && p.initializer === value && p.parent.flags & ts.NodeFlags.Const ? binding(p.name, call.getSourceFile()) : any
}

// Vite expands glob imports and template imports at build time. Undefined means
// that the pattern is dynamic and Vite leaves it to the browser. Syntax that is
// not translated here matches every file.
export function globPattern(node, file) {
  const text = n => ts.isStringLiteralLike(n = bare(n)) ? n.text : ts.isTemplateExpression(n)
    ? n.head.text + n.templateSpans.map(s => '*' + s.literal.text).join('')
    : ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.PlusToken ? text(n.left) + text(n.right) : '*'
  const pattern = text(node)
  if (/^\**$/.test(pattern)) return
  if (/[[\]()!\\]/.test(pattern)) return /./
  const path = pattern.startsWith('.') ? posix.join(posix.dirname(file.replaceAll('\\', '/')), pattern) : pattern.replace(/^[^/]*\//, '')
  let depth = 0
  const body = path.replace(/[.+^$|]/g, '\\$&').replace(/\*\*\/?|[*?{},]/g, m => m.startsWith('**') ? '.*' : m === '*' ? '[^/]*' : m === '?' ? '[^/]'
    : m === '{' ? (depth++, '(?:') : m === '}' ? (depth--, ')') : depth ? '|' : ',')
  return new RegExp((pattern.startsWith('.') ? '^' : '(?:^|/)') + body + '(?:(?:/index)?\\.[cm]?[jt]sx?)?$')
}
export function globMatcher(args, file) {
  const negative = n => ts.isStringLiteralLike(n) && n.text.startsWith('!')
  const excluded = args.filter(negative).map(n => globPattern(ts.factory.createStringLiteral(n.text.slice(1)), file)).filter(p => p && p.source !== '.')
  const included = args.filter(n => !negative(n)).map(n => globPattern(n, file)).filter(Boolean)
  return name => included.some(p => p.test(name)) && !excluded.some(p => p.test(name))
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
  const sources = program.getSourceFiles().filter(s => !s.isDeclarationFile && !program.isSourceFileFromExternalLibrary(s) && !testFile.test(s.fileName))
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
  const whole = new Map()
  const moduleOf = file => checker.getSymbolAtLocation(file)
  function openModules(source) {
    const open = (target, names, node) => {
      if (!target) return
      if (!whole.has(target)) whole.set(target, [])
      whole.get(target).push({ names, node })
    }
    for (const { node, args, names: listed, reads, glob } of moduleLoads(source)) {
      const target = !glob && args.length === 1 && ts.isStringLiteralLike(args[0]) ? checker.getSymbolAtLocation(args[0]) : undefined
      // A type assertion can hide which export a property access reads.
      const known = new Set(target && reads.length ? exportsOf(target).map(([, value]) => value) : [])
      const names = listed && [...listed, ...reads.filter(name => !known.has(symbol(name))).map(name => name.text)]
      if (target) open(target, names, node)
      else {
        const matches = globMatcher(args, source.fileName)
        for (const s of sources) if (matches(s.fileName.replaceAll('\\', '/'))) open(moduleOf(s), names, node)
      }
    }
    walk(source, n => {
      if (!ts.isIdentifier(n) || ts.isPropertyAccessExpression(n.parent) && n.parent.expression === n) return
      const s = symbol(n)
      if (s && s.flags & ts.SymbolFlags.ValueModule && !ts.isModuleDeclaration(n.parent) && !ts.isNamespaceExport(n.parent)) open(s, null, n)
    })
  }
  const exportsOf = (s, seen = new Set()) => {
    if (!s || seen.has(s)) return []
    seen.add(s)
    return checker.getExportsOfModule(s).flatMap(e => {
      const value = alias(e)
      return value && value.flags & ts.SymbolFlags.ValueModule ? [[e.name, value], ...exportsOf(value, seen).map(([, inner]) => [e.name, inner])] : [[e.name, value]]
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
    const d = helper.declarations?.find(x => x.body) ?? helper.valueDeclaration, fn = d && ts.isVariableDeclaration(d) ? d.initializer : d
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
  const at = node => {
    const file = node.getSourceFile()
    return file.fileName.split('/').pop() + ':' + (file.getLineAndCharacterOfPosition(node.getStart()).line + 1)
  }
  for (const [target, loads] of whole)
    for (const [name, value] of exportsOf(target)) {
      const load = tracked.has(value) && loads.find(l => !l.names || l.names.includes(name))
      if (load) report('Unresolved IPC payload (function also reachable through a whole-module import). ' + name + ' at ' + at(tracked.get(value)) +
        ' is rewritten for IPC data, and ' + at(load.node) + (load.names ? ' reads it from a loaded module. Import it by name.'
          : ' loads its whole module. Move it to a module that is only imported by name.'), tracked.get(value), [load.node])
    }
  return {
    // Files that the program does not contain cannot be checked. Name the
    // exports of a module that they must not use.
    has: id => sources.includes(program.getSourceFile(id)),
    // Vite and TypeScript have to agree on the module that a specifier names.
    target: node => checker.getSymbolAtLocation(node)?.declarations?.find(ts.isSourceFile)?.fileName,
    matching: matches => sources.map(s => s.fileName).filter(name => matches(name.replaceAll('\\', '/'))),
    exposed(id) {
      const target = program.getSourceFile(id)
      return new Set(target ? exportsOf(moduleOf(target)).filter(([, value]) => tracked.has(value) || value === backend || events.has(value)).map(([name]) => name) : [])
    },
    unit(id, code) {
      const source = program.getSourceFile(id)
      if (!source) return
      const involved = edits.has(source) || errors.has(source) || source === owner || participants.has(source) || [...explicit].some(n => n.getSourceFile() === source)
      if (source.text !== code.replace(/^\uFEFF/, '')) {
        if (involved) throw new Error('Unresolved IPC payload (source changed before IPC transform): ' + id)
        return
      }
      return { source, checker, origins, forwards, builtin, explicit: [...explicit].filter(n => n.getSourceFile() === source),
        edits: edits.get(source), error: errors.get(source) }
    }
  }
}
