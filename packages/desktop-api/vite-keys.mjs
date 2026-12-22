import ts from 'typescript'

// A TypeScript this parameter is erased and takes no argument.
export const parametersOf = fn => fn.parameters.filter(p => !ts.isIdentifier(p.name) || p.name.text !== 'this')

// An expression with type arguments counts as a type node but holds a value.
export const typeOnly = n => ts.isTypeNode(n) && !ts.isExpressionWithTypeArguments(n)

// Application data without wire keys. It is traced only to find accesses that
// were already rewritten for a payload and would read undefined here.
const LOCAL = {}
LOCAL.items = LOCAL
// Another property of the same object. It has its own trace.
const OTHER = { type: 'other' }

// This module runs only in the build process. Flow starts at a resolved IPC
// call or subscription, never at a property spelling or a structurally similar type.
export function keyTransform({ contract, schema, symbol, change, error, uses = new Map(), sources, builtin, explicit }) {
  const keys = contract.logicalKeys
  const endpoints = new Map(schema.endpoints.map(e => [e.id, e]))
  const calls = [], rewritten = new Map(), fields = new Map()
  let origin, touches = 0, quiet = false
  const stop = new Error()
  const affected = new Map(), decisions = new Map(), carriers = new Map(), raws = new Map(), plain = [], tracked = new Map()
  const note = key => {
    if (!affected.has(key)) affected.set(key, new Set())
    affected.get(key).add(origin)
  }
  const hints = {
    'function also used outside this IPC flow': 'Use a separate function for data that does not come from this IPC flow.',
    'event handler also used outside this IPC flow': 'Call the handler only with data that the transport delivered.',
    'conflicting wire keys': 'This access also receives data without these wire keys. Use separate functions or event helpers.',
    'request shared with non-IPC code': 'Build the request in its own literal.',
    'mixed DTO returns': 'Return the payload in one place, or return values that were read from it.',
    'unobserved DTO return': 'No analyzed file uses this result. Return values that were read from the payload.',
    'default DTO': 'Read a value first and choose its fallback, such as item?.title ?? "none".',
    'assignment into a payload object': 'Create the object with all of its values.',
    'recursive DTO return': 'Return values that were read from the payload, such as {title: item.title}.'
  }
  const place = node => {
    const file = node.getSourceFile(), at = file.getLineAndCharacterOfPosition(node.getStart())
    return file.fileName.split('/').pop() + ':' + (at.line + 1) + ':' + (at.character + 1)
  }
  // Say what to write instead where the syntax around the value shows it.
  const advice = node => {
    const p = node.parent
    if (ts.isPropertyAccessExpression(p) && p.name === node) return 'Map the rows to plain values first, or use a for...of loop.'
    if (ts.isCallExpression(p) && p.arguments.includes(node) && ts.isIdentifier(p.expression) &&
        symbol(p.expression)?.declarations?.some(ts.isExportAssignment)) return 'Give the function of the default export a name.'
    if (ts.isCallExpression(p) && p.arguments.includes(node))
      return 'Call a function that this project declares and imports by name, or pass the values that it reads.'
    if (ts.isJsxExpression(p) || ts.isJsxSpreadAttribute(p)) return 'Pass the values that the component shows instead of the whole payload.'
  }
  function fail(node, reason = 'dynamic or escaping value', report = error, other) {
    if (quiet && reason !== 'conflicting wire keys') throw stop
    report('Unresolved IPC payload (' + reason + '). ' + place(node) + '. ' + (other ? 'Other use: ' + place(other) + '. ' : '') +
      (hints[reason] ?? advice(node) ?? 'Use a static property, a literal request or an explicit wire transport.'),
      node, new Set([...(affected.get(node) ?? []), origin].filter(Boolean)))
  }
  const set = (node, value) => {
    note(node)
    if (rewritten.has(node)) {
      if (rewritten.get(node) !== value) fail(node, 'conflicting wire keys')
      return
    }
    rewritten.set(node, value)
    change(node, value)
  }
  function resolve(s) {
    if (s?.$ref) return schema.definitions[s.$ref.slice('#/definitions/'.length)]
    if (s?.anyOf) return resolve(s.anyOf.find(t => t.type !== 'null'))
    return s
  }
  const contains = (shape, seen = new Set()) => {
    const s = resolve(shape)
    if (s === LOCAL) return true
    if (!s || seen.has(s)) return false
    seen.add(s)
    return s.oneOf?.some(t => contains(t, seen)) || contains(s.items, seen) ||
      contains(s.additionalProperties, seen) ||
      Object.entries(s.properties ?? {}).some(([k, v]) => Object.hasOwn(keys, k) || contains(v, seen))
  }
  function field(node) {
    if (fields.has(node)) explicit?.add(node)
    return fields.get(node)
  }
  function key(node) {
    if (ts.isComputedPropertyName(node)) node = node.expression
    if (fields.has(node)) return field(node)
    if (ts.isIdentifier(node) && !ts.isComputedPropertyName(node.parent) || ts.isStringLiteralLike(node) || ts.isNumericLiteral(node)) return node.text
    fail(node, 'dynamic property')
  }
  function member(shape, name, node) {
    const s = resolve(shape)
    if (s === LOCAL) {
      if (decisions.has(node) && (decisions.get(node) !== name || fields.has(node))) fail(node, 'conflicting wire keys')
      return [name, LOCAL]
    }
    if (s.carrier) {
      // A property that this literal leaves out reads as undefined.
      return decide(node, name, Object.hasOwn(s.properties, name) ? s.properties[name] : OTHER)
    }
    touches++
    const variants = s.oneOf ?? [s]
    const matches = variants.flatMap(t => {
      const declared = Object.entries(t.properties ?? {})
      const found = declared.filter(([wire]) => wire === name || Object.hasOwn(keys, wire) && keys[wire] === name)
      if (found.length || !t.additionalProperties) return found
      if (name in Object.prototype) fail(node, 'inherited property ' + name)
      // Dictionaries, extension data and skipped members keep their names. The
      // serializer would silently drop a misspelled member of an open contract.
      if (declared.some(([wire]) => Object.hasOwn(keys, wire) && keys[wire].toLowerCase() === name.toLowerCase()))
        fail(node, 'property ' + name + ' differs only by case')
      return [[name, t.additionalProperties]]
    })
    if (!matches.length) fail(node, 'unknown property ' + name)
    const [wire, value] = matches[0]
    if (matches.some(([k, v]) => k !== wire || JSON.stringify(v) !== JSON.stringify(value) && (contains(v) || contains(value))))
      fail(node, 'ambiguous union member')
    return decide(node, wire, value)
  }
  function decide(node, wire, value) {
    note(node)
    if (decisions.has(node) && decisions.get(node) !== wire) fail(node, 'conflicting wire keys')
    if (!quiet) decisions.set(node, wire)
    return [wire, value]
  }
  // A member without wire keys can reach an access that another payload
  // rewrote. Remember it with its call context and trace it at the end.
  function later(node, shape, run) {
    const s = resolve(shape)
    if (quiet || s && (s.const !== undefined || s.enum || typeof s.type === 'string' && !['object', 'array'].includes(s.type))) return
    if (!raws.has(node)) raws.set(node, new Map())
    remember(raws.get(node), { run })
  }
  const ids = new Map(), number = value => ids.get(value) ?? (ids.set(value, ids.size), ids.size - 1)
  function remember(contexts, extra) {
    let path = ''
    for (const [k, v] of origins) path += number(k) + ':' + number(v) + ','
    for (const [k, v] of forwarded) path += ';' + number(k) + ':' + number(v)
    if (!contexts.has(path)) contexts.set(path, { root: origin, origins: new Map(origins), forwarded: new Map(forwarded), ...extra })
  }
  // A property of a carrier can be filled in after its literal. Follow the new
  // value through every use of the same variable.
  function assigned(access, node, name) {
    const p = access.parent
    // ({old: view.old} = source) and [view.old] = source
    let pattern = access
    while (ts.isPropertyAssignment(pattern.parent) && pattern.parent.initializer === pattern || ts.isObjectLiteralExpression(pattern.parent) ||
           ts.isArrayLiteralExpression(pattern.parent) || ts.isSpreadElement(pattern.parent) || ts.isSpreadAssignment(pattern.parent)) pattern = pattern.parent
    if (!quiet && pattern !== access && (ts.isBinaryExpression(pattern.parent) && pattern.parent.left === pattern &&
        pattern.parent.operatorToken.kind === ts.SyntaxKind.EqualsToken || ts.isForOfStatement(pattern.parent) && pattern.parent.initializer === pattern))
      fail(access, 'assignment into a payload object')
    if (quiet || !ts.isBinaryExpression(p) || p.left !== access || p.operatorToken.kind < ts.SyntaxKind.FirstAssignment ||
        p.operatorToken.kind > ts.SyntaxKind.LastAssignment) return
    const value = p.right
    if (absent(value) || ts.isLiteralExpression(value) || ts.isTemplateExpression(value) || ts.isPrefixUnaryExpression(value) ||
        [ts.SyntaxKind.TrueKeyword, ts.SyntaxKind.FalseKeyword].includes(value.kind)) return
    const d = ts.isIdentifier(node) ? symbol(node)?.valueDeclaration : undefined
    let literal = d && ts.isVariableDeclaration(d) ? d.initializer : undefined
    while (literal && unwrap(literal)) literal = literal.expression
    if (!literal || !carriers.has(literal)) fail(access, 'assignment into a payload object')
    if (!raws.has(p)) raws.set(p, new Map())
    remember(raws.get(p), { run() {
      for (const use of uses.get(symbol(node)) ?? []) output(use, { carrier: true, properties: { [name]: LOCAL } })
    } })
  }
  function carrier(literal) {
    if (!carriers.has(literal)) carriers.set(literal, { properties: new Set(), contexts: new Map() })
    remember(carriers.get(literal).contexts)
    return carriers.get(literal).properties
  }
  function replay(contexts, analyze, run) {
    for (const context of contexts.values()) {
      origin = context.root
      for (const [fn, site] of context.origins) origins.set(fn, site)
      for (const [handler, target] of context.forwarded) forwarded.set(handler, target)
      analyze(() => guard(() => (run ?? context.run)()))
      origins.clear()
      forwarded.clear()
    }
  }
  // One unsupported use of application data must not hide its other uses.
  function guard(run) {
    if (!quiet) return run()
    try { run() } catch (e) { if (e !== stop) throw e }
  }
  const unwrap = n => ts.isParenthesizedExpression(n) || ts.isAsExpression(n) ||
    ts.isNonNullExpression(n) || ts.isSatisfiesExpression(n) || ts.isTypeAssertionExpression(n)
  const absent = node => node.kind === ts.SyntaxKind.NullKeyword ||
    ts.isIdentifier(node) && node.text === 'undefined' && !symbol(node)?.declarations?.length
  function alternatives(values, shape, seen) {
    const combined = new Set()
    for (const value of values) {
      const branch = new Set(seen)
      input(value, shape, branch)
      for (const name of branch) combined.add(name)
    }
    for (const name of combined) seen.add(name)
  }
  function input(node, shape, seen = new Set()) {
    if (!contains(shape)) return node && later(node, shape, () => input(node, LOCAL))
    if (!node) fail(origin, 'missing IPC request')
    if (unwrap(node)) return input(node.expression, shape, seen)
    if (absent(node)) return
    if (ts.isConditionalExpression(node)) return alternatives([node.whenTrue, node.whenFalse], shape, seen)
    if (ts.isCallExpression(node)) {
      const fn = functionOf(node.expression)
      if (fn) {
        if (active.has(fn)) fail(node, 'recursive request factory')
        const result = returnValues(fn)
        if (!result.length) fail(node, 'missing request factory result')
        if (fn !== node.expression) incoming(fn, -1, node.expression)
        active.add(fn)
        try {
          alternatives(result, shape, seen)
        } finally { active.delete(fn) }
        return
      }
    }
    if (ts.isIdentifier(node)) {
      const sym = symbol(node), d = sym?.valueDeclaration
      if (d && ts.isParameter(d) && ts.isIdentifier(d.name) && !d.initializer && !d.dotDotDotToken) {
        if (active.has(d)) fail(node, 'recursive request')
        if (hasArguments(d.parent)) fail(d, 'untracked arguments object')
        active.add(d)
        requestUses.add(node)
        note(node)
        try {
          const refs = references(d.parent)
          if (!refs.length) fail(node, 'unobserved request source')
          const args = refs.map(ref => {
            const call = ref.parent
            if (!ts.isCallExpression(call) || call.expression !== ref || call.arguments.some(ts.isSpreadElement))
              fail(ref, 'indirect request source')
            const arg = call.arguments[parametersOf(d.parent).indexOf(d)]
            if (!arg) fail(ref, 'missing request source')
            return arg
          })
          alternatives(args, shape, seen)
        } finally { active.delete(d) }
        return
      }
      if (!d || !ts.isVariableDeclaration(d) || !(d.parent.flags & ts.NodeFlags.Const) || !d.initializer ||
          exported(d))
        fail(node, 'request shared with non-IPC code')
      if (active.has(d)) fail(node, 'recursive request')
      requestUses.add(node)
      note(node)
      active.add(d)
      try { return input(d.initializer, shape, seen) } finally { active.delete(d) }
    }
    const s = resolve(shape)
    if (s.items && ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression) &&
        builtin?.(node.expression.expression, 'Array') && node.expression.name.text === 'map' && node.arguments[0] && ts.isArrowFunction(node.arguments[0]) &&
        !ts.isBlock(node.arguments[0].body)) return input(node.arguments[0].body, s.items)
    if (s.items && ts.isArrayLiteralExpression(node)) {
      for (const item of node.elements) ts.isSpreadElement(item) ? input(item.expression, shape) : input(item, s.items)
      return
    }
    if (!ts.isObjectLiteralExpression(node) || s.items && s !== LOCAL) fail(node, 'non-literal request')
    if (s.oneOf) {
      const variants = s.oneOf.filter(t => Object.entries(t.properties).every(([name, v]) => {
        if (!Object.hasOwn(v, 'const')) return true
        const prop = node.properties.find(p => p.name && key(p.name) === name)
        const init = prop?.initializer
        if (!init) return false
        if (ts.isStringLiteralLike(init)) return init.text === v.const
        if (ts.isNumericLiteral(init)) return Number(init.text) === v.const
        return ts.isPrefixUnaryExpression(init) && init.operator === ts.SyntaxKind.MinusToken &&
          ts.isNumericLiteral(init.operand) && -Number(init.operand.text) === v.const
      }))
      if (variants.length !== 1) fail(node, 'unknown discriminator')
      return input(node, variants[0], seen)
    }
    if (s === LOCAL) {
      for (const p of node.properties) guard(() => {
        if (ts.isSpreadAssignment(p)) return input(p.expression, LOCAL)
        member(s, key(p.name), p.name)
        input(p.initializer ?? p.name, LOCAL)
      })
      return
    }
    for (const p of node.properties) {
      if (ts.isSpreadAssignment(p)) {
        input(p.expression, shape, seen)
        continue
      }
      if (!ts.isPropertyAssignment(p) && !ts.isShorthandPropertyAssignment(p)) fail(p, 'spread or accessor')
      if (!s.properties && s.additionalProperties) {
        input(p.initializer ?? p.name, s.additionalProperties)
        continue
      }
      const name = key(p.name)
      const [wire, child] = member(s, name, p.name)
      if (seen.has(wire)) fail(p, 'duplicate property')
      seen.add(wire)
      if (wire !== name) set(p.name, JSON.stringify(wire) + (ts.isShorthandPropertyAssignment(p) ? ': ' + name : ''))
      input(p.initializer ?? p.name, child)
    }
  }
  function bind(name, shape, mode) { guard(() => bindTo(name, shape, mode)) }
  function bindTo(name, shape, mode) {
    if (!contains(shape)) return later(name, shape, () => bind(name, LOCAL, mode))
    if (!mode && ts.isArrayBindingPattern(name) && resolve(shape).items) {
      for (const p of name.elements) guard(() => {
        if (ts.isOmittedExpression(p)) return
        if (p.initializer && shape !== LOCAL) fail(p, 'default DTO')
        bind(p.name, p.dotDotDotToken ? shape : resolve(shape).items)
      })
      return
    }
    if (ts.isObjectBindingPattern(name) && !mode) {
      const removed = new Set()
      for (const p of name.elements) guard(() => {
        if (p.dotDotDotToken) {
          const s = resolve(shape)
          if (s === LOCAL) {
            bind(p.name, LOCAL)
            return
          }
          if (!s.properties || s.oneOf) fail(p, 'ambiguous rest binding')
          bind(p.name, { carrier: s.carrier, additionalProperties: s.additionalProperties, properties: Object.fromEntries(Object.entries(s.properties).filter(([k]) => !removed.has(k))) })
          return
        }
        const prop = p.propertyName ?? p.name
        const logical = key(prop)
        const [wire, child] = member(shape, logical, prop)
        removed.add(wire)
        if (logical !== wire) set(prop, JSON.stringify(wire) + (p.propertyName ? '' : ': ' + logical))
        if (p.initializer && child !== LOCAL && contains(child)) fail(p, 'default DTO')
        bind(p.name, child)
      })
      return
    }
    if (!ts.isIdentifier(name) || !symbol(name)) fail(name)
    if (symbol(name).declarations?.length > 1) fail(name, 'redeclared variable')
    for (const use of uses.get(symbol(name)) ?? []) output(use, shape, mode)
  }
  const active = new Set(), consumers = new Map(), requestUses = new Set()
  const forwarded = new Map(), origins = new Map(), delivered = new Set(), walking = new Map(), recursions = [], returned = new Set()
  const returns = new Map()
  function returnValues(fn) {
    if (returns.has(fn)) return returns.get(fn)
    const result = []
    function visit(n) {
      if (ts.isFunctionLike(n)) return
      if (ts.isReturnStatement(n)) { if (n.expression) result.push(n.expression) }
      else ts.forEachChild(n, visit)
    }
    if (ts.isBlock(fn.body)) visit(fn.body)
    else result.push(fn.body)
    returns.set(fn, result)
    return result
  }
  const exported = d => d.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword) ||
    ts.isVariableDeclaration(d) && d.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)
  function references(fn) {
    const d = ts.isVariableDeclaration(fn.parent) ? fn.parent : fn
    if (!d.name || !ts.isIdentifier(d.name) || !ts.isVariableDeclaration(d) && !ts.isFunctionDeclaration(d)) fail(fn, 'untracked callback')
    if (!sources && exported(d)) fail(fn, 'untracked function export')
    if (!quiet) tracked.set(symbol(d.name), d.name)
    const refs = (uses.get(symbol(d.name)) ?? []).map(ref => ts.isPropertyAccessExpression(ref.parent) && ref.parent.name === ref ? ref.parent : ref)
    const named = refs.filter(ref => ts.isExportSpecifier(ref.parent) || ts.isExportAssignment(ref.parent))
    if (!sources && named.length) fail(fn, 'untracked function export')
    return named.length ? refs.filter(ref => !named.includes(ref)) : refs
  }
  function incoming(fn, index, site) {
    if (quiet || !site || site === fn) return
    if (!consumers.has(fn)) consumers.set(fn, new Map())
    const params = consumers.get(fn)
    if (!params.has(index)) params.set(index, new Set())
    params.get(index).add(site)
    note(site)
  }
  function verify(report = error, analyze = fn => fn()) {
    origin = undefined
    for (const [fn, params] of consumers) {
      for (const [index, sites] of params) {
        for (const use of references(fn)) {
          if (sites.has(use)) continue
          const call = use.parent
          if (index >= 0 && ts.isCallExpression(call) && call.expression === use &&
              call.arguments[index]?.kind === ts.SyntaxKind.NullKeyword) continue
          for (const site of sites) fail(site, 'function also used outside this IPC flow', report, use)
          fail(fn, 'function also used outside this IPC flow', report, use)
          break
        }
      }
    }
    for (const use of requestUses)
      for (const ref of uses.get(symbol(use)) ?? [])
        if (!requestUses.has(ref)) fail(use, 'request shared with non-IPC code', report, ref)
    for (const { fn, root, site } of recursions) {
      if (!returned.has(fn)) continue
      origin = root
      fail(site ?? fn, 'recursive DTO return', report)
    }
    // Follow the application data next to a payload in the same object, and
    // events without wire keys that pass through the same shared helper.
    quiet = true
    for (const [literal, { properties, contexts }] of carriers) {
      for (const prop of literal.properties) {
        const value = prop.initializer ?? prop.name
        if (properties.has(prop) || absent(value) || ts.isLiteralExpression(value) || ts.isTemplateExpression(value) ||
            [ts.SyntaxKind.TrueKeyword, ts.SyntaxKind.FalseKeyword].includes(value.kind)) continue
        const shape = { carrier: true, properties: Object.fromEntries(literal.properties.map(p => [key(p.name), p === prop ? LOCAL : OTHER])) }
        replay(contexts, analyze, () => output(literal, shape))
      }
    }
    for (const contexts of raws.values()) replay(contexts, analyze)
    for (const { call, wrapper } of plain) {
      origin = call
      analyze(() => guard(() => subscribe(call, LOCAL, wrapper)))
    }
    quiet = false
    return tracked
  }
  function functionOf(node) {
    if (!node) return
    if (ts.isArrowFunction(node) || ts.isFunctionExpression(node) && !node.asteriskToken) return node
    if (sources && ts.isPropertyAccessExpression(node) && ts.isIdentifier(node.expression) &&
        symbol(node.expression)?.flags & ts.SymbolFlags.ValueModule) node = node.name
    if (!ts.isIdentifier(node)) return
    const d = symbol(node)?.valueDeclaration
    if (!d || d.getSourceFile().isDeclarationFile || sources && !sources.has(d.getSourceFile())) return
    if (ts.isFunctionDeclaration(d) && symbol(node).declarations.filter(x => x.body).length > 1) return
    if (ts.isFunctionDeclaration(d) && d.body && !d.asteriskToken) return d
    if (ts.isVariableDeclaration(d) && d.parent.flags & ts.NodeFlags.Const && d.initializer &&
        (ts.isArrowFunction(d.initializer) || ts.isFunctionExpression(d.initializer) && !d.initializer.asteriskToken)) return d.initializer
  }
  function hasArguments(fn) {
    function visit(n) {
      if (ts.isFunctionLike(n) && !ts.isArrowFunction(n)) return false
      // The name of a shorthand property is also a reference.
      if (ts.isIdentifier(n) && n.text === 'arguments' && (n.parent.name !== n || ts.isShorthandPropertyAssignment(n.parent))) return true
      return ts.forEachChild(n, visit)
    }
    return !ts.isArrowFunction(fn) && (fn.parameters.some(visit) || visit(fn.body))
  }
  function parameter(fn, index, shape, mode, caller) {
    const param = parametersOf(fn)[index]
    if (!param || param.dotDotDotToken || param.initializer) fail(fn, 'callback parameters')
    if (active.has(param)) {
      if (mode || walking.get(param) !== resolve(shape)) fail(param, 'recursive DTO flow')
      touches++
      if (!quiet) recursions.push({ fn, root: origin, site: caller })
      return
    }
    if (hasArguments(fn)) fail(fn, 'untracked arguments object')
    active.add(param)
    walking.set(param, resolve(shape))
    origins.set(fn, caller)
    try { bind(param.name, shape, mode) } finally {
      active.delete(param)
      origins.delete(fn)
    }
  }
  function callback(node, shape) {
    const fn = functionOf(node)
    if (!fn) fail(node ?? origin, 'indirect callback')
    const params = parametersOf(fn)
    // Array callbacks also receive the source array.
    if (params.length > 2 || params.some(p => p.dotDotDotToken) || params[0]?.initializer)
      fail(fn, 'callback parameters')
    // A callback without parameters still receives the payload.
    if (hasArguments(fn)) fail(fn, 'untracked arguments object')
    if (params[0]) {
      const before = touches
      parameter(fn, 0, shape, undefined, node.parent)
      if (before !== touches || consumers.has(fn)) incoming(fn, 0, node)
    }
  }
  // Shared helpers can wrap each other. The transport calls the innermost
  // callback, and every projection hands its value to the next handler.
  function subscribe(call, payload, wrapper) {
    const links = []
    for (let link = wrapper; link; link = link.next) {
      if (link.ambiguous || links.includes(link)) fail(link.ambiguous ?? call, 'ambiguous event forwarding')
      links.push(link)
    }
    let target = call.arguments[1]
    delivered.clear()
    try {
      for (const link of links) {
        if (!link.callback) continue
        forwarded.set(link.handler, target)
        target = link.callback
      }
      callback(target, payload)
    } finally { for (const link of links) forwarded.delete(link.handler) }
    if (quiet) return
    // A helper that hands its handler straight to the transport is checked once.
    for (const link of links) if (!link.callback && !link.passed) {
      if (!checked.has(link.handler)) handlerUses(link)
      checked.add(link.handler)
    } else if (!link.callback || [...delivered].some(c => symbol(c.expression) === link.handler)) handlerUses(link)
  }
  const tested = (p, node) => ts.isIfStatement(p) && p.expression === node || ts.isConditionalExpression(p) && p.condition === node ||
    ts.isBinaryExpression(p) && p.left === node && p.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken ||
    ts.isPrefixUnaryExpression(p) && p.operator === ts.SyntaxKind.ExclamationToken ||
    ts.isBinaryExpression(p) && [ts.SyntaxKind.EqualsEqualsToken, ts.SyntaxKind.EqualsEqualsEqualsToken,
      ts.SyntaxKind.ExclamationEqualsToken, ts.SyntaxKind.ExclamationEqualsEqualsToken].includes(p.operatorToken.kind)
  // The subscriber is rewritten for the payload. Other calls or escapes of the
  // same handler inside the shared helper would hand it untransformed data.
  // The helper that calls the transport is the trust boundary. It may store the
  // handler and pass on what it received, but an object of this project that
  // spells the original member names can never be a delivered payload.
  const names = new Set(Object.values(keys)), checked = new Set()
  function handlerUses({ fn, handler, passed }, known = new Map(), seen = new Set(), visits = new Map()) {
    if (hasArguments(fn)) fail(fn, 'untracked arguments object')
    for (let ref of uses.get(handler) ?? []) {
      if (ts.isPropertyAccessExpression(ref.parent) && ref.parent.name === ref) ref = ref.parent
      while (unwrap(ref.parent)) ref = ref.parent
      const p = ref.parent, call = ts.isCallExpression(p) && p.expression === ref ? p : undefined
      if (tested(p, ref) || ts.isTypeOfExpression(p)) continue
      if (call && (!call.arguments.length || absent(call.arguments[0]) || delivered.has(call))) continue
      const reject = () => fail(ref, 'event handler also used outside this IPC flow')
      if (passed) {
        if (passed.has(ref)) continue
        reject()
      }
      const built = node => spelled(node, known)
      if (call && built(call.arguments[0])) reject()
      if (ts.isPropertyAccessExpression(p) && ts.isCallExpression(p.parent) && p.parent.expression === p && p.parent.arguments.some(built)) reject()
      if (ts.isVariableDeclaration(p) && p.initializer === ref && ts.isIdentifier(p.name) && !seen.has(p)) {
        seen.add(p)
        handlerUses({ fn, handler: symbol(p.name) }, known, seen, visits)
      }
      // {event, handle}: follow the member, and a function that destructures it.
      if ((ts.isShorthandPropertyAssignment(p) || ts.isPropertyAssignment(p) && p.initializer === ref) && !ts.isComputedPropertyName(p.name) && !seen.has(p)) {
        seen.add(p)
        for (const member of uses.keys()) if (member !== handler && member?.declarations?.includes(p)) handlerUses({ fn, handler: member }, known, seen, visits)
        const object = p.parent, call = object.parent
        const target = ts.isCallExpression(call) && call.arguments.includes(object) ? projectFunction(call.expression) : undefined
        const pattern = target && parametersOf(target)[call.arguments.indexOf(object)]?.name
        const element = pattern && ts.isObjectBindingPattern(pattern) && pattern.elements.find(e => (e.propertyName ?? e.name).text === p.name.text)
        if (element && ts.isIdentifier(element.name)) handlerUses({ fn: target, handler: symbol(element.name) }, known, seen, visits)
      }
      if (!ts.isCallExpression(p) || !p.arguments.includes(ref)) continue
      // Another function of this project may call the handler with its own
      // arguments. Any other function gets the handler and the values beside it.
      const target = projectFunction(p.expression), own = target && parametersOf(target)[p.arguments.indexOf(ref)]
      if (!target) {
        // Timers, promises and collections call the handler with what they hold.
        const to = p.expression, method = ts.isPropertyAccessExpression(to) ? to.name : to, from = ts.isPropertyAccessExpression(to) ? to.expression : undefined
        if (ts.isIdentifier(method) && ['setTimeout', 'setInterval'].includes(method.text) && p.arguments.slice(2).some(built)) reject()
        if (from && (builtin?.(from, 'Promise') ? built(from) : collection(from) && spelled(from, known, [null]))) reject()
      } else if (own && ts.isIdentifier(own.name)) {
        // The same call can run with other values when its caller runs again.
        const { values, given } = argumentsOf(target, p, known)
        const before = visits.get(p) ?? []
        if (before.some(b => b.every((node, n) => node === given[n]))) continue
        visits.set(p, [...before, given])
        handlerUses({ fn: target, handler: symbol(own.name) }, values, seen, visits)
      }
    }
  }
  // The arguments of one call. Each keeps the arguments that were known around it.
  function argumentsOf(fn, call, known) {
    const values = new Map(known), given = [], spread = call.arguments.findIndex(ts.isSpreadElement)
    parametersOf(fn).forEach((param, n) => {
      values.delete(param)
      if (param.dotDotDotToken || spread >= 0 && n >= spread || !call.arguments[n]) return given.push(undefined)
      let value = { node: call.arguments[n], known }
      for (;;) {
        const d = ts.isIdentifier(value.node) ? symbol(value.node)?.valueDeclaration : undefined
        if (!d || !value.known.has(d) || uses.get(symbol(value.node))?.some(ref => ts.isPropertyAccessExpression(ref.parent) || ts.isBinaryExpression(ref.parent))) break
        value = value.known.get(d)
      }
      given.push(value.node)
      values.set(param, value)
    })
    return { values, given }
  }
  // Methods and overloads are project functions here. Their bodies are only searched.
  function projectFunction(node) {
    const fn = functionOf(node)
    if (fn) return fn
    const sym = symbol(ts.isPropertyAccessExpression(node) ? node.name : node)
    for (const d of sym?.declarations ?? []) {
      const value = ts.isPropertyAssignment(d) || ts.isPropertyDeclaration(d) || ts.isVariableDeclaration(d) ? d.initializer : d
      if (value && ts.isFunctionLike(value) && value.body && (!sources || sources.has(value.getSourceFile()))) return value
    }
  }
  // The calls that run a function, also when another function returns it first.
  function callsOf(fn, seen = new Set()) {
    if (seen.has(fn)) return []
    seen.add(fn)
    const named = sym => (uses.get(sym) ?? []).map(ref => ts.isPropertyAccessExpression(ref.parent) && ref.parent.name === ref ? ref.parent : ref)
      .map(ref => ref.parent).filter(p => ts.isCallExpression(p) && !p.arguments.some(a => a === undefined))
    const own = ts.isVariableDeclaration(fn.parent) ? fn.parent.name : fn.name
    const direct = own && symbol(own) ? named(symbol(own)).filter(p => projectFunction(p.expression) === fn) : []
    const maker = ts.findAncestor(fn.parent, ts.isFunctionLike)
    if (!maker?.body || !returnValues(maker).includes(fn)) return direct
    return [...direct, ...callsOf(maker, seen).flatMap(made => ts.isCallExpression(made.parent) && made.parent.expression === made ? [made.parent]
      : ts.isVariableDeclaration(made.parent) && ts.isIdentifier(made.parent.name) ? named(symbol(made.parent.name)).filter(p => ts.isIdentifier(p.expression) && symbol(p.expression) === symbol(made.parent.name)) : [])]
  }
  const global = (node, ...names) => ts.isIdentifier(node) && names.includes(node.text) &&
    !symbol(node)?.declarations?.some(d => !sources || sources.has(d.getSourceFile()))
  const collection = node => ['Array', 'ReadonlyArray', 'Map', 'Set'].find(type => builtin?.(node, type))
  // Whether the value at a property path can be, or contain, an object of this
  // project with original names. null stands for an element or an unknown name.
  // Functions outside the project count only when they return what they got.
  // A node is visited once per path and set of arguments, and for few paths.
  function spelled(node, known, path = [], search = { seen: new Map(), contexts: new Map() }) {
    while (unwrap(node) || ts.isAwaitExpression(node)) node = node.expression
    if (!search.seen.has(known)) search.seen.set(known, new Map())
    const seen = search.seen.get(known)
    if (!seen.has(node)) seen.set(node, new Set())
    if (path.length > 4) path = path.slice(0, 4)
    if (seen.get(node).size > 12) path = [null]
    const key = JSON.stringify(path)
    if (seen.get(node).has(key)) return false
    seen.get(node).add(key)
    const follow = (n, at = path) => Boolean(n) && spelled(n, known, at, search)
    const [first, ...rest] = path
    if (ts.isSpreadElement(node)) return follow(node.expression, [null, ...path])
    if (ts.isObjectLiteralExpression(node)) return node.properties.some(p => {
      if (ts.isSpreadAssignment(p)) return follow(p.expression)
      const name = p.name && !ts.isComputedPropertyName(p.name) ? p.name.text : null
      if (path.length && first !== null && name !== null && name !== first) return false
      if (ts.isGetAccessorDeclaration(p)) return !path.length && names.has(name) || returnValues(p).some(r => follow(r, rest))
      return !path.length && names.has(name) || follow(p.initializer ?? (ts.isShorthandPropertyAssignment(p) ? p.name : undefined), rest)
    })
    if (ts.isArrayLiteralExpression(node)) return node.elements.some(e => follow(e, rest))
    if (ts.isConditionalExpression(node)) return follow(node.whenTrue) || follow(node.whenFalse)
    if (ts.isBinaryExpression(node)) {
      const kind = node.operatorToken.kind, either = [ts.SyntaxKind.AmpersandAmpersandToken, ts.SyntaxKind.BarBarToken, ts.SyntaxKind.QuestionQuestionToken].includes(kind)
      return (either || kind === ts.SyntaxKind.CommaToken || replaces(kind)) && follow(node.right) || either && follow(node.left)
    }
    if (ts.isPropertyAccessExpression(node)) {
      const field = symbol(node.name)
      if (field?.valueDeclaration && ts.isPropertyDeclaration(field.valueDeclaration) && (follow(field.valueDeclaration.initializer) || stored(field, path, follow))) return true
      return follow(node.expression, [node.name.text, ...path])
    }
    if (ts.isElementAccessExpression(node)) return follow(node.expression, [ts.isStringLiteralLike(node.argumentExpression) ? node.argumentExpression.text : null, ...path])
    if (ts.isNewExpression(node)) {
      const [arg] = node.arguments ?? []
      if (collection(node) === 'Map') return follow(arg, path.length ? [null, null, ...rest] : path)
      return Boolean(collection(node)) && (node.arguments ?? []).some(a => follow(a))
    }
    if (ts.isCallExpression(node)) {
      const target = projectFunction(node.expression), callee = node.expression
      if (target) {
        const { values, given } = argumentsOf(target, node, known), before = search.contexts.get(target) ?? []
        let context = before.find(b => b.given.every((n, i) => n === given[i]))
        if (!context) search.contexts.set(target, [...before, context = { values, given }])
        return returnValues(target).some(r => spelled(r, context.values, path, search))
      }
      if (global(callee, 'structuredClone')) return follow(node.arguments[0])
      if (!ts.isPropertyAccessExpression(callee)) return false
      const name = callee.name.text, owner = callee.expression
      if (global(owner, 'Object') && ['assign', 'freeze', 'seal', 'preventExtensions', 'values'].includes(name) ||
          global(owner, 'Promise') && ['resolve', 'all', 'race', 'any'].includes(name)) return node.arguments.some(a => follow(a))
      if (global(owner, 'Array') && ['from', 'of'].includes(name)) return node.arguments.some(a => follow(a, name === 'of' ? rest : path))
      if (global(owner, 'JSON') && name === 'parse') {
        const text = node.arguments[0]
        return Boolean(text) && ts.isCallExpression(text) && ts.isPropertyAccessExpression(text.expression) &&
          global(text.expression.expression, 'JSON') && text.expression.name.text === 'stringify' && follow(text.arguments[0])
      }
      const promise = builtin?.(owner, 'Promise'), values = collection(owner)
      if (!promise && !values) return false
      const callback = ['map', 'flatMap', 'then', 'catch'].includes(name) ? functionOf(node.arguments[0]) : undefined
      if (callback && returnValues(callback).some(r => follow(r, name === 'map' ? rest : path))) return true
      return follow(owner, ['at', 'shift', 'pop', 'find', 'findLast', 'get'].includes(name) ? [null, ...path] : path)
    }
    if (!ts.isIdentifier(node)) return false
    const sym = symbol(node), d = sym?.valueDeclaration
    const given = (value, at) => spelled(value.node, value.known, at, search)
    // A destructured name reads a path of its parameter or variable.
    let owner = d, at = path
    for (; owner && !ts.isParameter(owner) && !ts.isVariableDeclaration(owner); owner = owner.parent.parent) {
      if (!ts.isBindingElement(owner)) return false
      if (follow(owner.initializer, at)) return true
      const name = owner.propertyName ?? owner.name
      if (!owner.dotDotDotToken) at = [ts.isObjectBindingPattern(owner.parent) && (ts.isIdentifier(name) || ts.isStringLiteralLike(name)) ? name.text : null, ...at]
    }
    if (!owner) return false
    if (follow(owner.initializer, at)) return true
    // The value itself can get another value or an original name later.
    if (stored(sym, path, follow)) return true
    if (ts.isParameter(owner)) {
      if (known.has(owner)) return given(known.get(owner), at)
      const fn = owner.parent, index = parametersOf(fn).indexOf(owner), p = fn.parent
      // Built-in collections and promises call an inline function with their values.
      if (index === 0 && ts.isCallExpression(p) && p.arguments[0] === fn && ts.isPropertyAccessExpression(p.expression)) {
        const from = p.expression.expression
        if (builtin?.(from, 'Promise') ? follow(from, at) : collection(from) && follow(from, [null, ...at])) return true
      }
      return callsOf(fn).some(call => follow(call.arguments[index], at))
    }
    if (ts.isForOfStatement(owner.parent.parent)) {
      const from = owner.parent.parent.expression
      return follow(from, [null, ...(collection(from) === 'Map' ? at.slice(1) : at)])
    }
    return false
  }
  const replaces = kind => [ts.SyntaxKind.EqualsToken, ts.SyntaxKind.BarBarEqualsToken, ts.SyntaxKind.AmpersandAmpersandEqualsToken, ts.SyntaxKind.QuestionQuestionEqualsToken].includes(kind)
  // Values that are assigned later, or put into an object or a collection.
  function stored(sym, path, follow) {
    return (uses.get(sym) ?? []).some(ref => {
      let target = ts.isPropertyAccessExpression(ref.parent) && ref.parent.name === ref ? ref.parent : ref
      const to = []
      const put = (value, into) => {
        if (into.slice(0, path.length).some((name, n) => name !== null && path[n] !== null && name !== path[n])) return false
        return into.slice(path.length).some(name => names.has(name)) || Boolean(value) && follow(value, path.slice(into.length))
      }
      for (;;) {
        while (unwrap(target.parent)) target = target.parent
        const p = target.parent
        if (ts.isForOfStatement(p) && p.initializer === target && !to.length) return follow(p.expression, [null, ...path])
        if (ts.isBinaryExpression(p) && p.left === target && replaces(p.operatorToken.kind)) return put(p.right, to)
        if (ts.isCallExpression(p) && p.arguments[0] === target && ts.isPropertyAccessExpression(p.expression) && p.expression.name.text === 'assign' &&
            global(p.expression.expression, 'Object')) return p.arguments.slice(1).some(a => put(a, to))
        if (ts.isPropertyAccessExpression(p) && p.expression === target) {
          if (ts.isCallExpression(p.parent) && p.parent.expression === p) {
            const args = p.parent.arguments, type = collection(target)
            if (!type || !['push', 'unshift', 'splice', 'fill', 'add', 'set'].includes(p.name.text)) return false
            return (type === 'Map' ? args.slice(1) : [...args]).some(a => put(a, [...to, null]))
          }
          to.push(p.name.text)
        } else if (ts.isElementAccessExpression(p) && p.expression === target) to.push(ts.isStringLiteralLike(p.argumentExpression) ? p.argumentExpression.text : null)
        else return false
        target = p
      }
    })
  }
  function output(node, shape, mode) { guard(() => outputTo(node, shape, mode)) }
  function outputTo(node, shape, mode) {
    if (!contains(shape)) return later(node, shape, () => output(node, LOCAL, mode))
    const p = node.parent
    if (unwrap(p)) return output(p, shape, mode)
    if (ts.isVariableDeclaration(p) && p.initializer === node) {
      if (!(p.parent.flags & ts.NodeFlags.Const) || p.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)) fail(p)
      return bind(p.name, shape, mode)
    }
    if (ts.isExpressionStatement(p) || ts.isVoidExpression(p) || ts.isTypeOfExpression(p)) return
    // A static application envelope can carry a DTO without changing its own
    // keys. Trace each value to its uses, never synthesize a DTO projection.
    if (!mode && (ts.isPropertyAssignment(p) && p.initializer === node ||
        ts.isShorthandPropertyAssignment(p) && p.name === node)) {
      const properties = Object.create(null)
      for (const prop of p.parent.properties) {
        if (!ts.isPropertyAssignment(prop) && !ts.isShorthandPropertyAssignment(prop))
          fail(prop, 'ambiguous carrier')
        const name = key(prop.name)
        if (Object.hasOwn(properties, name) || name === '__proto__') fail(prop, 'ambiguous carrier')
        properties[name] = prop === p ? shape : OTHER
      }
      if (!quiet) {
        carrier(p.parent).add(p)
      }
      return output(p.parent, { carrier: true, properties })
    }
    if (ts.isSpreadAssignment(p)) fail(node, 'DTO spread into an untracked object')
    if (ts.isCallExpression(p) && p.expression === node) fail(node, 'DTO invoked as a function')
    if (ts.isCallExpression(p) && p.arguments.includes(node)) {
      const target = ts.isIdentifier(p.expression) && forwarded.get(symbol(p.expression))
      if (target && p.arguments[0] === node) {
        delivered.add(p)
        return callback(target, shape)
      }
      const fn = functionOf(p.expression)
      if (fn) {
        if (p.arguments.some(ts.isSpreadElement)) fail(node, 'spread call arguments')
        const index = p.arguments.indexOf(node), before = touches
        parameter(fn, index, shape, mode, p)
        if (before !== touches || consumers.get(fn)?.has(index)) incoming(fn, index, p.expression)
        return
      }
      if (!mode && ts.isPropertyAccessExpression(p.expression) && ts.isIdentifier(p.expression.expression) &&
          p.expression.expression.text === 'Array' && (!symbol(p.expression.expression) || builtin?.(p.expression.expression, 'ArrayConstructor')) && p.expression.name.text === 'isArray') return
    }
    if (ts.isConditionalExpression(p) && p.condition !== node) {
      const other = p.whenTrue === node ? p.whenFalse : p.whenTrue
      if (other.kind === ts.SyntaxKind.NullKeyword || resolve(shape).items &&
          ts.isArrayLiteralExpression(other) && !other.elements.length) return output(p, shape, mode)
      fail(node, 'mixed conditional result')
    }
    if (ts.isBinaryExpression(p) && [ts.SyntaxKind.QuestionQuestionToken, ts.SyntaxKind.BarBarToken].includes(p.operatorToken.kind)) {
      if (p.left === node && (p.right.kind === ts.SyntaxKind.NullKeyword ||
          resolve(shape).items && ts.isArrayLiteralExpression(p.right) && !p.right.elements.length))
        return output(p, shape, mode)
      if (p.left === node) fail(node, 'default DTO')
    }
    if (ts.isReturnStatement(p) || ts.isArrowFunction(p) && p.body === node) {
      const fn = ts.isArrowFunction(p) ? p : ts.findAncestor(p, ts.isFunctionLike)
      if (!fn || fn.asteriskToken) fail(node)
      const async = fn.modifiers?.some(m => m.kind === ts.SyntaxKind.AsyncKeyword)
      const site = origins.get(fn)
      if (!quiet) returned.add(fn)
      // Results such as {ok, item} may come from several literals. Each one is
      // traced for the properties that do not hold a payload.
      const others = returnValues(fn).filter(r => r !== node && !absent(r)).map(r => { while (unwrap(r)) r = r.expression; return r })
      if (others.length && !(shape?.carrier && others.every(r => ts.isObjectLiteralExpression(r) &&
          r.properties.every(x => ts.isPropertyAssignment(x) || ts.isShorthandPropertyAssignment(x))))) fail(node, 'mixed DTO returns')
      if (!quiet) for (const literal of others) carrier(literal)
      if (site && ts.isCallExpression(site)) {
        if (site.arguments[0] && functionOf(site.arguments[0]) === fn) {
          const method = site.expression.name?.text
          if (method === 'then') return output(site, shape, 'promise')
          if (method === 'map' && !async && !mode) return output(site, { items: shape })
          fail(node, 'escaping callback result')
        }
        if (functionOf(site.expression) === fn) return output(site, shape, async ? 'promise' : mode)
      }
      if (ts.isCallExpression(fn.parent) && fn.parent.arguments.includes(fn) && !fn.parent.arguments.some(ts.isSpreadElement)) {
        const call = fn.parent, method = call.expression
        if (ts.isPropertyAccessExpression(method) && call.arguments[0] === fn && call.arguments.length === 1) {
          if (method.name.text === 'then' && builtin?.(method.expression, 'Promise'))
            return output(call, shape, 'promise')
          if (method.name.text === 'map' && builtin?.(method.expression, 'Array')) {
            if (!mode && !async) return output(call, { items: shape })
            const all = call.parent
            if (ts.isCallExpression(all) && all.arguments[0] === call && ts.isPropertyAccessExpression(all.expression) &&
                all.expression.name.text === 'all' && ts.isIdentifier(all.expression.expression) &&
                all.expression.expression.text === 'Promise' && builtin(all.expression.expression, 'PromiseConstructor'))
              return output(all, { items: shape }, 'promise')
          }
        }
        const outer = functionOf(fn.parent.expression)
        const runner = outer && parametersOf(outer)[fn.parent.arguments.indexOf(fn)]
        if (runner && ts.isIdentifier(runner.name) && !runner.dotDotDotToken && !runner.initializer) {
          if (hasArguments(outer)) fail(outer, 'untracked arguments object')
          const calls = uses.get(symbol(runner.name)) ?? []
          const values = returnValues(outer).filter(r => !absent(r))
          // Only transparent invocation wrappers. Every successful return
          // and every use of the supplied callback must agree.
          const invoked = values.map(r => {
            const d = ts.isIdentifier(r) ? symbol(r)?.valueDeclaration : undefined
            const value = d && ts.isVariableDeclaration(d) && d.parent.flags & ts.NodeFlags.Const && uses.get(symbol(r))?.length === 1 ? d.initializer : r
            return value && ts.isAwaitExpression(value) ? value.expression : value
          })
          if (calls.length && calls.length === values.length &&
              calls.every(ref => ts.isCallExpression(ref.parent) && ref.parent.expression === ref && invoked.includes(ref.parent))) {
            return output(fn.parent, shape, mode === 'promise' || async ||
              outer.modifiers?.some(m => m.kind === ts.SyntaxKind.AsyncKeyword) ? 'promise' : mode)
          }
        }
      }
      const refs = references(fn)
      if (!refs.length) fail(node, 'unobserved DTO return')
      if (active.has(fn)) fail(node, 'recursive DTO return')
      active.add(fn)
      try {
        for (const use of refs) {
          if (!ts.isCallExpression(use.parent) || use.parent.expression !== use) fail(use, 'indirect DTO return')
          output(use.parent, shape, async ? 'promise' : mode)
        }
      } finally { active.delete(fn) }
      return
    }
    if (mode === 'promise' && ts.isArrayLiteralExpression(p) && ts.isCallExpression(p.parent) &&
        p.parent.arguments[0] === p && !p.elements.some(ts.isSpreadElement)) {
      const call = p.parent, method = call.expression
      if (ts.isPropertyAccessExpression(method) && ts.isIdentifier(method.expression) &&
          method.expression.text === 'Promise' && (!symbol(method.expression) || builtin?.(method.expression, 'PromiseConstructor')) &&
          ['all', 'allSettled'].includes(method.name.text) && ts.isAwaitExpression(call.parent)) {
        const decl = call.parent.parent
        if (ts.isVariableDeclaration(decl) && ts.isArrayBindingPattern(decl.name) &&
            decl.parent.flags & ts.NodeFlags.Const && !exported(decl) && !decl.name.elements.some(e => e.dotDotDotToken)) {
          const el = decl.name.elements[p.elements.indexOf(node)]
          if (!el || ts.isOmittedExpression(el)) return
          if (el.initializer) fail(el, 'default DTO')
          return bind(el.name, method.name.text === 'all' ? shape : { properties: { status: {}, reason: {}, value: shape } })
        }
      }
    }
    if (mode === 'promise' && ts.isAwaitExpression(p)) return output(p, shape)
    if (mode === 'stream' && ts.isForOfStatement(p) && p.awaitModifier && ts.isVariableDeclarationList(p.initializer))
      return bind(p.initializer.declarations[0].name, shape)
    if (ts.isPropertyAccessExpression(p) && p.expression === node && ts.isCallExpression(p.parent) && p.parent.expression === p) {
      if (mode === 'promise' && p.name.text === 'then') {
        if (p.parent.arguments.length > 1) fail(node, 'mixed promise handlers')
        return callback(p.parent.arguments[0], shape)
      }
      if (mode === 'promise' && p.name.text === 'finally') return output(p.parent, shape, mode)
      if (mode === 'promise' && p.name.text === 'catch') {
        const fn = functionOf(p.parent.arguments[0])
        if (!fn || returnValues(fn).some(r => !absent(r) &&
            !(resolve(shape).items && ts.isArrayLiteralExpression(r) && !r.elements.length)))
          fail(node, 'mixed promise fallback')
        return output(p.parent, shape, mode)
      }
      if (mode === 'stream' && ['return', 'throw'].includes(p.name.text)) return
      if (!mode && resolve(shape).items && p.name.text === 'entries' && ts.isForOfStatement(p.parent.parent)) {
        const loop = p.parent.parent
        const binding = loop.initializer.declarations?.[0]?.name
        if (!binding || !ts.isArrayBindingPattern(binding) || binding.elements.some(e => e.dotDotDotToken || e.initializer))
          fail(node, 'indirect array entries')
        const item = binding.elements[1]
        if (item && !ts.isOmittedExpression(item)) bind(item.name, resolve(shape).items)
        return
      }
      if (!mode && resolve(shape).items && ['sort', 'toSorted'].includes(p.name.text)) {
        const fn = functionOf(p.parent.arguments[0])
        if (!fn || parametersOf(fn).length !== 2) fail(node, 'untracked sort comparator')
        for (const i of [0, 1]) {
          parameter(fn, i, resolve(shape).items, undefined, p.parent)
          incoming(fn, i, p.parent.arguments[0])
        }
        return output(p.parent, shape)
      }
      if (!mode && resolve(shape).items && ['find', 'findLast', 'filter'].includes(p.name.text)) {
        callback(p.parent.arguments[0], resolve(shape).items)
        return output(p.parent, p.name.text === 'filter' ? shape : resolve(shape).items)
      }
      if (!mode && resolve(shape).items && ['slice', 'reverse', 'toReversed'].includes(p.name.text)) return output(p.parent, shape)
      if (!mode && resolve(shape).items && p.name.text === 'at') return output(p.parent, resolve(shape).items)
      if (!mode && shape !== LOCAL && resolve(shape).items && ['reduce', 'reduceRight', 'concat', 'splice', 'toSpliced', 'push', 'pop', 'shift', 'unshift', 'flat', 'fill', 'join', 'includes', 'indexOf', 'lastIndexOf', 'keys', 'values', 'with'].includes(p.name.text))
        fail(p.name, 'unsupported array method ' + p.name.text)
      if (!mode && resolve(shape).items && ['map', 'forEach', 'some', 'every', 'flatMap', 'findIndex', 'findLastIndex'].includes(p.name.text))
        return callback(p.parent.arguments[0], resolve(shape).items)
    }
    if (mode) fail(node, mode + ' escapes its consumer')
    const s = resolve(shape)
    if (s.items && ts.isForOfStatement(p) && p.expression === node && ts.isVariableDeclarationList(p.initializer))
      return bind(p.initializer.declarations[0].name, s.items)
    if (tested(p, node)) return
    if (ts.isBinaryExpression(p) && p.operatorToken.kind === ts.SyntaxKind.InKeyword &&
        p.right === node && ts.isStringLiteralLike(p.left)) {
      const [wire] = member(shape, p.left.text, p.left)
      if (wire !== p.left.text) set(p.left, JSON.stringify(wire))
      return
    }
    if (ts.isElementAccessExpression(p) && p.expression === node) {
      if (s.items && !(s === LOCAL && (ts.isStringLiteralLike(p.argumentExpression) || fields.has(p.argumentExpression)))) {
        if (ts.isStringLiteralLike(p.argumentExpression) && p.argumentExpression.text === 'length') return
        return output(p, s.items)
      }
      if (!s.properties && s.additionalProperties) {
        if (ts.isStringLiteralLike(p.argumentExpression)) return output(p, member(s, p.argumentExpression.text, p.argumentExpression)[1])
        return output(p, s.additionalProperties)
      }
      const arg = p.argumentExpression
      if (!ts.isStringLiteralLike(arg) && !fields.has(arg)) fail(arg, 'dynamic property')
      const name = field(arg) ?? arg.text
      if (s.carrier) assigned(p, node, name)
      const [wire, child] = member(s, name, arg)
      if (wire !== name) set(arg, JSON.stringify(wire))
      return output(p, child)
    }
    if (ts.isPropertyAccessExpression(p) && p.expression === node) {
      if (s.items && s !== LOCAL && p.name.text === 'length') return
      if (s.carrier) assigned(p, node, p.name.text)
      const [wire, child] = member(s, p.name.text, p.name)
      if (wire !== p.name.text) {
        if (ts.isJsxOpeningLikeElement(p.parent) || ts.isJsxClosingElement(p.parent)) fail(p)
        // Replace the dot too. Base64url keys need not be JS identifiers.
        const dot = p.getChildren().find(n => n.kind === ts.SyntaxKind.DotToken || n.kind === ts.SyntaxKind.QuestionDotToken)
        set(dot, p.questionDotToken ? '?.' : '')
        set(p.name, '[' + JSON.stringify(wire) + ']')
      }
      return output(p, child)
    }
    fail(node)
  }
  return {
    field(access, wire) { fields.set(access, wire) },
    command(access, wire, descriptor) {
      origin = access
      const e = endpoints.get(wire)
      if (!e) fail(access, 'missing endpoint schema')
      if (!contains(e.request) && !contains(e.result)) return
      const call = access.parent
      if (!ts.isCallExpression(call) || (descriptor ? call.arguments[0] !== access ||
          !ts.isPropertyAccessExpression(call.expression) || call.expression.name.text !== e.kind : call.expression !== access))
        fail(access, 'indirect command')
      calls.push({ call, e, descriptor })
    },
    verify,
    event(call, wire, wrapper) {
      const payload = schema.events[wire]
      if (contains(payload)) calls.push({ call, payload, wrapper })
      else if (wrapper) plain.push({ call, wrapper })
    },
    finish(visit, analyze = fn => fn()) {
      if (!calls.length) return
      visit?.(n => {
        if (!ts.isIdentifier(n) || n.parent.name === n && !ts.isShorthandPropertyAssignment(n.parent) && !ts.isExportSpecifier(n.parent) ||
            ts.isBindingElement(n.parent) && n.parent.propertyName === n) return
        const sym = symbol(n)
        if (!sym) return
        if (!uses.has(sym)) uses.set(sym, [])
        uses.get(sym).push(n)
      })
      for (const { call, e, descriptor, payload, wrapper } of calls.splice(0)) {
        origin = call
        if (payload) subscribe(call, payload, wrapper)
        else {
          // Resolve the two sides independently so a bad request doesn't
          // hide a valid consumer of a shared callback in another file.
          analyze(() => input(call.arguments[descriptor ? 1 : 0], e.request))
          analyze(() => output(call, e.result, ['stream', 'uploadStream'].includes(e.kind) ? 'stream' : 'promise'))
        }
      }
    }
  }
}
