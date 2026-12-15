import ts from 'typescript'

// This module runs only in the build process. Flow starts at a resolved IPC
// call or subscription, never at a property spelling or a structurally similar type.
export function keyTransform({ contract, schema, symbol, change, error }) {
  const keys = contract.logicalKeys
  const endpoints = new Map(schema.endpoints.map(e => [e.id, e]))
  const calls = [], rewritten = new Map(), uses = new Map(), fields = new Map()
  const fail = (node, reason = 'dynamic or escaping value') => error(
    'Unresolved IPC payload (' + reason + '). Use a static property, a literal request or an explicit wire transport.', node)
  const set = (node, value) => {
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
    if (!s || seen.has(s)) return false
    seen.add(s)
    return s.oneOf?.some(t => contains(t, seen)) || contains(s.items, seen) ||
      contains(s.additionalProperties, seen) ||
      Object.entries(s.properties ?? {}).some(([k, v]) => Object.hasOwn(keys, k) || contains(v, seen))
  }
  function key(node) {
    if (ts.isComputedPropertyName(node)) node = node.expression
    if (fields.has(node)) return fields.get(node)
    if (ts.isIdentifier(node) && !ts.isComputedPropertyName(node.parent) || ts.isStringLiteralLike(node) || ts.isNumericLiteral(node)) return node.text
    fail(node, 'dynamic property')
  }
  function member(shape, name, node) {
    const s = resolve(shape)
    const matches = (s.oneOf ?? [s]).flatMap(t => Object.entries(t.properties ?? {})
      .filter(([wire]) => wire === name || Object.hasOwn(keys, wire) && keys[wire] === name))
    if (!matches.length) {
      if (!s.properties && s.additionalProperties) return [name, s.additionalProperties]
      fail(node, 'unknown property ' + name)
    }
    const [wire, value] = matches[0]
    if (matches.some(([k, v]) => k !== wire || JSON.stringify(v) !== JSON.stringify(value) && (contains(v) || contains(value))))
      fail(node, 'ambiguous union member')
    return [wire, value]
  }
  const unwrap = n => ts.isParenthesizedExpression(n) || ts.isAsExpression(n) ||
    ts.isNonNullExpression(n) || ts.isSatisfiesExpression(n) || ts.isTypeAssertionExpression(n)
  function input(node, shape) {
    if (!contains(shape)) return
    if (!node) throw new Error('Missing IPC request')
    if (unwrap(node)) return input(node.expression, shape)
    if (node.kind === ts.SyntaxKind.NullKeyword || ts.isIdentifier(node) && node.text === 'undefined' && !symbol(node)) return
    if (ts.isConditionalExpression(node)) {
      input(node.whenTrue, shape)
      return input(node.whenFalse, shape)
    }
    if (ts.isIdentifier(node)) {
      const sym = symbol(node), d = sym?.valueDeclaration
      if (!d || !ts.isVariableDeclaration(d) || !(d.parent.flags & ts.NodeFlags.Const) || !d.initializer ||
          uses.get(sym)?.length !== 1 || ts.isVariableStatement(d.parent.parent) && d.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword))
        fail(node, 'request shared with non-IPC code')
      return input(d.initializer, shape)
    }
    const s = resolve(shape)
    if (s.items && ts.isArrayLiteralExpression(node)) {
      for (const item of node.elements) input(item, s.items)
      return
    }
    if (!ts.isObjectLiteralExpression(node) || s.items) fail(node, 'non-literal request')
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
      return input(node, variants[0])
    }
    const seen = new Set()
    for (const p of node.properties) {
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
  function bind(name, shape, mode) {
    if (!contains(shape)) return
    if (ts.isObjectBindingPattern(name) && !mode) {
      for (const p of name.elements) {
        if (p.dotDotDotToken) fail(p, 'rest binding')
        const prop = p.propertyName ?? p.name
        const logical = key(prop)
        const [wire, child] = member(shape, logical, prop)
        if (logical !== wire) set(prop, JSON.stringify(wire) + (p.propertyName ? '' : ': ' + logical))
        if (p.initializer && contains(child)) fail(p, 'default DTO')
        bind(p.name, child)
      }
      return
    }
    if (!ts.isIdentifier(name)) fail(name)
    for (const use of uses.get(symbol(name)) ?? []) output(use, shape, mode)
  }
  function callback(fn, shape) {
    if (!fn || !ts.isArrowFunction(fn) && !ts.isFunctionExpression(fn)) fail(fn ?? calls[0].call, 'indirect callback')
    if (fn.parameters.length > 2 || fn.parameters[0]?.dotDotDotToken || fn.parameters[0]?.initializer)
      fail(fn, 'callback parameters')
    if (fn.parameters[0]) bind(fn.parameters[0].name, shape)
  }
  function output(node, shape, mode) {
    if (!contains(shape)) return
    const p = node.parent
    if (unwrap(p)) return output(p, shape, mode)
    if (ts.isVariableDeclaration(p) && p.initializer === node) {
      if (!(p.parent.flags & ts.NodeFlags.Const) || p.parent.parent.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)) fail(p)
      return bind(p.name, shape, mode)
    }
    if (ts.isExpressionStatement(p) || ts.isVoidExpression(p)) return
    if (mode === 'promise' && ts.isAwaitExpression(p)) return output(p, shape)
    if (mode === 'stream' && ts.isForOfStatement(p) && p.awaitModifier && ts.isVariableDeclarationList(p.initializer))
      return bind(p.initializer.declarations[0].name, shape)
    if (ts.isPropertyAccessExpression(p) && p.expression === node && ts.isCallExpression(p.parent) && p.parent.expression === p) {
      if (mode === 'promise' && p.name.text === 'then') return callback(p.parent.arguments[0], shape)
      if (mode === 'stream' && ['return', 'throw'].includes(p.name.text)) return
      if (!mode && resolve(shape).items && ['map', 'forEach', 'some', 'every'].includes(p.name.text))
        return callback(p.parent.arguments[0], resolve(shape).items)
    }
    if (mode) fail(node, mode + ' escapes its consumer')
    const s = resolve(shape)
    if (s.items && ts.isForOfStatement(p) && p.expression === node && ts.isVariableDeclarationList(p.initializer))
      return bind(p.initializer.declarations[0].name, s.items)
    if (ts.isIfStatement(p) && p.expression === node || ts.isConditionalExpression(p) && p.condition === node ||
        ts.isBinaryExpression(p) && p.left === node && p.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken ||
        ts.isPrefixUnaryExpression(p) && p.operator === ts.SyntaxKind.ExclamationToken ||
        ts.isBinaryExpression(p) && [ts.SyntaxKind.EqualsEqualsToken, ts.SyntaxKind.EqualsEqualsEqualsToken,
          ts.SyntaxKind.ExclamationEqualsToken, ts.SyntaxKind.ExclamationEqualsEqualsToken].includes(p.operatorToken.kind)) return
    if (ts.isElementAccessExpression(p) && p.expression === node) {
      if (s.items) return output(p, s.items)
      if (!s.properties && s.additionalProperties) return output(p, s.additionalProperties)
      const arg = p.argumentExpression
      if (!ts.isStringLiteralLike(arg) && !fields.has(arg)) fail(arg, 'dynamic property')
      const name = fields.get(arg) ?? arg.text
      const [wire, child] = member(s, name, arg)
      if (wire !== name) set(arg, JSON.stringify(wire))
      return output(p, child)
    }
    if (ts.isPropertyAccessExpression(p) && p.expression === node) {
      if (s.items && p.name.text === 'length') return
      const [wire, child] = member(s, p.name.text, p.name)
      if (wire !== p.name.text) {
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
      const e = endpoints.get(wire)
      if (!e) fail(access, 'missing endpoint schema')
      if (!contains(e.request) && !contains(e.result)) return
      const call = access.parent
      if (!ts.isCallExpression(call) || (descriptor ? call.arguments[0] !== access ||
          !ts.isPropertyAccessExpression(call.expression) || call.expression.name.text !== e.kind : call.expression !== access))
        fail(access, 'indirect command')
      calls.push({ call, e, descriptor })
    },
    event(call, wire) {
      const payload = schema.events[wire]
      if (contains(payload)) calls.push({ call, payload })
    },
    finish(visit) {
      if (!calls.length) return
      visit(n => {
        if (!ts.isIdentifier(n) || n.parent.name === n && !ts.isShorthandPropertyAssignment(n.parent) && !ts.isExportSpecifier(n.parent) ||
            ts.isBindingElement(n.parent) && n.parent.propertyName === n) return
        const sym = symbol(n)
        if (!sym) return
        if (!uses.has(sym)) uses.set(sym, [])
        uses.get(sym).push(n)
      })
      for (const { call, e, descriptor, payload } of calls) {
        if (payload) callback(call.arguments[1], payload)
        else {
          input(call.arguments[descriptor ? 1 : 0], e.request)
          output(call, e.result, ['stream', 'uploadStream'].includes(e.kind) ? 'stream' : 'promise')
        }
      }
    }
  }
}
