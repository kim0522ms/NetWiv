import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from '../../packages/desktop-api/node_modules/typescript/lib/typescript.js';
import { constructorTypeAssertions } from '../NetWiv.Desktop.Generators.Numeric.Consumer/constructor-types.mjs';

const directory = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(directory, '../..');
// Match an isolated dotnet --artifacts-path build when supplied by the caller.
const artifactArguments = process.argv[2] ? ['--artifacts-path', path.resolve(root, process.argv[2])] : [];
// Simulate an enclosing build overriding SDK default glob exclusions. Even then,
// persisted output from earlier RID/non-RID builds must not reenter Compile.
const evaluated = JSON.parse(execFileSync('dotnet', ['msbuild', path.join(directory, 'NetWiv.Desktop.Generators.Consumer.csproj'),
  '-nologo', '-verbosity:quiet', '-target:NetWivExcludeGeneratedConsumerSources', '-getItem:Compile',
  '-p:Configuration=Release', '-p:DefaultItemExcludes='], { cwd: root, encoding: 'utf8' }));
const inputs = evaluated.Items.Compile.map(item => item.Identity.replaceAll('\\', '/'));
assert.equal(inputs.some(file => file.includes('/netwiv-generated/')), false);
for (const file of ['Program.cs', 'DtoFieldScenarios.cs', 'ManualContracts.cs', 'TaggedScenarios.cs', 'PolicyScenarios.cs', 'StandardWireScenarios.cs', 'ModernWireScenarios.cs', 'ReadOnlyScenarios.cs']) assert.equal(inputs.includes(file), true);
// The generated managed consumer must already be built. Its optional output is
// synthetic assertion input, not a retained execution report.
const output = execFileSync('dotnet', ['run', '--project', directory, '-c', 'Release', ...artifactArguments, '--no-build', '--', '--print-contract-fixtures'],
  { cwd: root, encoding: 'utf8' });
const fixtures = JSON.parse(output.trim().split(/\r?\n/).at(-1));
const actual = fixtures.generated;
assert.deepEqual(fixtures.polymorphic, { kind: 'text', text: 'explicit-metadata' });
assert.equal(fixtures.encoded, 'encoded:7');
assert.equal(actual.title, 'inherited');
assert.equal(actual.baseField, '9223372036854775807');
assert.equal(actual.count, 7);
assert.deepEqual(Object.keys(actual).sort(), ['baseField', 'count', 'title', 'wire-map']);
assert.equal(Object.hasOwn(actual['wire-map'], '__proto__'), true);
assert.equal(actual['wire-map'].__proto__, '9223372036854775807');
assert.equal(actual['wire-map'].constructor, null);
assert.equal(actual['wire-map'].A, '1');
assert.equal(actual['wire-map'].a, '2');
assert.equal(Object.getPrototypeOf(actual['wire-map']), Object.prototype);

const marker = '// netwiv-desktop-contract-v1:';
const source = fs.readFileSync(path.join(directory,
  'obj/netwiv-generated/Release/net8.0/NetWiv.Desktop.Generators/NetWiv.Desktop.Generators.DesktopEndpointGenerator/NetWivDesktopFrontendContract.g.cs'), 'utf8');
const contract = JSON.parse(Buffer.from(source.split(marker)[1].trim(), 'base64').toString());
const schema = JSON.parse(contract.schema);
const typeName = schema.endpoints.find(endpoint => endpoint.id === 'field-dto').result.$ref.split('/').at(-1);
const taggedType = schema.endpoints.find(endpoint => endpoint.id === 'generic-tagged').result.$ref.split('/').at(-1);
const interfaceType = schema.endpoints.find(endpoint => endpoint.id === 'tagged-interface').result.$ref.split('/').at(-1);
const directType = schema.endpoints.find(endpoint => endpoint.id === 'tagged-direct').result.$ref.split('/').at(-1);
assert.match(typeName, /^Dto\d+Output$/);
assert.equal(schema.endpoints.some(endpoint => endpoint.id.startsWith('manual-')), false);
const explicit = fs.readFileSync(path.join(directory, 'manual-descriptors.mts'), 'utf8').replace(/^import.*$/m, '');
let typedFixture = `${contract.typescript}\n${explicit}\n${constructorTypeAssertions(contract, schema)}\nconst actual: ${typeName} = ${JSON.stringify(actual)};\n` +
  `const polymorphic: ManualMessageWire = ${JSON.stringify(fixtures.polymorphic)};\nconst encoded: ManualEncodedWire = ${JSON.stringify(fixtures.encoded)};\n` +
  `const tagged: ${taggedType} = ${JSON.stringify(fixtures.generatedTagged)};\nconst entry: ${interfaceType} = ${JSON.stringify(fixtures.generatedInterface)};\n` +
  `const direct: ${directType} = ${JSON.stringify(fixtures.generatedDirect)};\n` +
  'void actual; void polymorphic; void encoded; void tagged; void entry; void direct;\n';
typedFixture += `const manualConstructorOutput: {constructor:number} = ${JSON.stringify(fixtures.manualConstructor)}; void manualConstructorOutput;\n` +
  'manualConstructorArguments({}); manualConstructorArguments({constructor:8});\n';

const endpoint = id => schema.endpoints.find(item => item.id === id);
typedFixture += `
declare const client: Desktop.DesktopClient;
const commands = createCommands(client);
const sum: Promise<number> = commands['scoped.sum']({ left: 1, right: null });
const cleared: Promise<null> = commands['scoped.clear']({});
commands.notify({ message: 'hello' });
// @ts-expect-error nullable arguments still require a key
commands['scoped.sum']({left: 1});
// @ts-expect-error injected parameters are not part of the request
commands['scoped.sum']({left: 1, right: 2, service: null});
void sum; void cleared;
const bytes: AsyncIterableIterator<Uint8Array> = commands['scoped.echo']({}, [new Uint8Array([1])]);
const pieces: AsyncIterableIterator<number> = commands['scoped.pieces']({}, bytes);
void pieces;
// @ts-expect-error an upload with a streamed result still needs input
commands['scoped.echo']({});
commands.body(7, new Uint8Array([1, 2, 3]));
commands['body-only']({}, new ArrayBuffer(3));
// @ts-expect-error the body is required
commands['body-only']({});
const progress: EventPayloads['progress'] = { completed: 1, total: 2 };
void progress;
commands['integer-keys']({ '18446744073709551615': { '-9223372036854775808': 'exact' } });
// @ts-expect-error event fields are numeric
const invalidProgress: EventPayloads['progress'] = { completed: '1', total: 2 };
void invalidProgress;
const task: Promise<number> = commands.task(1, { signal: new AbortController().signal });
const stream: AsyncIterableIterator<DecimalString> = commands.stream(true, { bufferSize: 2 });
const binary: AsyncIterableIterator<Uint8Array> = commands.binary(false);
const upload: Promise<DecimalString> = commands.upload(true, [new Uint8Array()]);
void task; void stream; void binary; void upload;
// @ts-expect-error the command takes a number
commands.task('1');
// @ts-expect-error a source is required
commands.upload(false);
// @ts-expect-error only streams accept credit options
commands.task(1, { bufferSize: 8 });
`;
const shape = (id, direction) => endpoint(id)[direction];
for (const [id, name] of [['policy-camel', 'policyCamel'], ['policy-camel', 'policyValues'], ['policy-snake', 'policySnake'],
  ['policy-generic', 'policyGeneric'], ['policy-readonly', 'policyReadonly'], ['policy-defaults', 'policyDefaults'],
  ['standard-scalars', 'standardScalars'], ['standard-collections', 'standardCollections']]) {
  const type = shape(id, 'result').$ref.split('/').at(-1);
  typedFixture += `const ${name}: ${type} = ${JSON.stringify(fixtures[name])}; void ${name};\n`;
}
const standardInputType = shape('standard-collections', 'request').$ref.split('/').at(-1);
typedFixture += `const standardInput: ${standardInputType} = ${JSON.stringify(fixtures.standardInput)}; void standardInput;\n`;
const renamedDeclaration = contract.typescript.split('\n').find(line => line.includes('[\"modern-enum\"]:'));
const renamedOutput = renamedDeclaration.slice(renamedDeclaration.indexOf('defineEndpoint<') + 'defineEndpoint<'.length, renamedDeclaration.lastIndexOf('>(')).split(', ')[1];
typedFixture += `const modernRenamed: ${renamedOutput} = ${JSON.stringify(fixtures.modernRenamed)}; void modernRenamed;\n`;
for (const [index,fixture] of [...fixtures.readonly,...fixtures.presets].entries()) {
  const declaration=contract.typescript.split('\n').find(line=>line.trimStart().startsWith('['+JSON.stringify(fixture.endpoint)+']:'));
  const [requestType,resultType]=declaration.slice(declaration.indexOf('defineEndpoint<')+'defineEndpoint<'.length,declaration.lastIndexOf('>(')).split(', ');
  typedFixture+=`const readonlyInput${index}: ${requestType} = ${JSON.stringify(fixture.input)}; void readonlyInput${index};\nconst readonlyOutput${index}: ${resultType} = ${JSON.stringify(fixture.output)}; void readonlyOutput${index};\n`;
}
const inputType = shape('policy-camel', 'request').$ref.split('/').at(-1);
typedFixture += `const policyInput: ${inputType} = ${JSON.stringify(fixtures.policyInput)}; void policyInput;\n`;
assert.equal(Object.hasOwn(fixtures.policyCamel, 'inputOnly'), false);
assert.equal(Object.hasOwn(fixtures.policyCamel, 'urlValue'), true);
assert.equal(Object.hasOwn(fixtures.policySnake, 'url_value'), false);
assert.equal(Object.hasOwn(fixtures.policySnake, 'field'), true); // extension data, not an included CLR field
assert.equal(Object.hasOwn(fixtures.policySnake, 'computed'), true);
assert.equal(Object.hasOwn(fixtures.policySnake, 'output_only'), true);
assert.equal(Object.hasOwn(fixtures.policySnake, 'input_only'), false);

// Check the emitted schema subset against the actual runtime JSON, including
// recursive references and closed union variants. No application converter is inferred.
function matches(shape, value) {
  if (Object.keys(shape).length === 0) return true;
  if (shape.$ref) return matches(schema.definitions[shape.$ref.split('/').at(-1)], value);
  if (shape.anyOf) return shape.anyOf.some(option => matches(option, value));
  if (shape.oneOf) return shape.oneOf.filter(option => matches(option, value)).length === 1;
  if (Object.hasOwn(shape, 'const')) return Object.is(shape.const, value);
  if (shape.enum && !shape.enum.includes(value)) return false;
  if (shape.type === 'null') return value === null;
  if (shape.type === 'string') return typeof value === 'string' && (!Object.hasOwn(shape, 'minLength') || [...value].length >= shape.minLength) && (!Object.hasOwn(shape, 'maxLength') || [...value].length <= shape.maxLength) && (!shape.pattern || new RegExp(shape.pattern).test(value));
  if (shape.type === 'boolean') return typeof value === 'boolean';
  if (shape.type === 'integer') return Number.isInteger(value);
  if (shape.type === 'number') return typeof value === 'number' && Number.isFinite(value);
  if (shape.type === 'array') return Array.isArray(value) && value.every(item => matches(shape.items, item));
  if (shape.type === 'object') return value !== null && typeof value === 'object' && !Array.isArray(value) &&
    (shape.required ?? []).every(name => Object.hasOwn(value, name)) && Object.keys(value).every(name =>
      Object.hasOwn(shape.properties ?? {}, name) ? matches(shape.properties[name], value[name]) :
        typeof shape.additionalProperties === 'object' ? matches(shape.additionalProperties, value[name]) : shape.additionalProperties !== false);
  throw new Error('Unexpected generated schema shape');
}
const taggedSchema = schema.endpoints.find(endpoint => endpoint.id === 'generic-tagged').result;
assert.equal(matches(taggedSchema, fixtures.generatedTagged), true);
assert.equal(matches(schema.endpoints.find(endpoint => endpoint.id === 'tagged-interface').result, fixtures.generatedInterface), true);
const directSchema = schema.endpoints.find(endpoint => endpoint.id === 'tagged-direct').result;
assert.equal(matches(directSchema, fixtures.generatedDirect), true);
assert.equal(matches(directSchema, { kind: 1, ...fixtures.generatedDirect }), false);
const malformed = structuredClone(fixtures.generatedTagged);
malformed.value.kind = 'unknown'; assert.equal(matches(taggedSchema, malformed), false);
malformed.value.kind = '1'; malformed.value.extra = true; assert.equal(matches(taggedSchema, malformed), false);
for (const [id, name] of [['policy-camel', 'policyCamel'], ['policy-camel', 'policyValues'], ['policy-snake', 'policySnake'],
  ['policy-generic', 'policyGeneric'], ['policy-readonly', 'policyReadonly'], ['policy-defaults', 'policyDefaults'],
  ['standard-scalars', 'standardScalars'], ['standard-collections', 'standardCollections']])
  assert.equal(matches(shape(id, 'result'), fixtures[name]), true, `${id} actual output schema`);
assert.equal(matches(shape('policy-camel', 'request'), fixtures.policyInput), true);
assert.equal(matches(shape('policy-camel', 'request'), {}), true);
assert.equal(matches(shape('policy-camel', 'request'), {field: 'invalid'}), false);
assert.equal(matches(shape('policy-generic', 'request'), {value: 7}), false);
assert.equal(matches(shape('policy-generic', 'request'), {value: '7'}), true);
assert.equal(matches(shape('standard-collections', 'request'), fixtures.standardInput), true);
assert.equal(matches(shape('standard-collections', 'request'), {...fixtures.standardInput, mutable: [1]}), false);
assert.equal(matches(shape('standard-char', 'request'), '한'), true);
assert.equal(matches(shape('standard-char', 'request'), ''), false);
assert.equal(matches(shape('standard-char', 'request'), 'ab'), false);
assert.equal(fixtures.standardScalars.character, '\uD55C');
assert.equal(matches(shape('standard-char', 'request'), '\uD83D\uDE00'), false);
assert.equal(matches(shape('standard-char', 'request'), '\uD800'), false);
assert.equal(matches(shape('modern-enum', 'result'), fixtures.modernRenamed), true);
for(const fixture of [...fixtures.readonly,...fixtures.presets]) {
  assert.equal(matches(shape(fixture.endpoint,'request'),fixture.input),true,fixture.endpoint+' input');
  assert.equal(matches(shape(fixture.endpoint,'result'),fixture.output),true,fixture.endpoint+' output');
}
const definition=(id,direction)=>schema.definitions[(shape(id,direction).anyOf??[shape(id,direction)]).find(item=>item.$ref).$ref.split('/').at(-1)];
assert.equal(definition('preset-web','request')['x-netwiv-propertyNameComparison'],'ordinal-ignore-case');
assert.deepEqual(definition('preset-general','request').required,[]);
assert.deepEqual(definition('preset-strict','request').required,['Count','Text']);
assert.equal(definition('preset-strict','request')['x-netwiv-duplicateProperties'],'reject');
assert.equal(definition('preset-strict-override','request')['x-netwiv-duplicateProperties'],'last-wins');
assert.equal(definition('preset-strict','result').properties.Text.type,'string');
assert.ok(definition('preset-general','result').properties.Text.anyOf);
assert.equal(definition('preset-general-values','result').properties.Exact.type,'integer');
assert.equal(definition('preset-general-values','result').properties.Price.type,'number');
assert.equal(definition('preset-general-values','result').properties.Named.anyOf[0].enum[0],'Named');
assert.equal(definition('preset-general-values','result').properties.Data.anyOf[0].contentEncoding,'base64');
assert.ok(definition('preset-strict-values','result').properties.Names.items.anyOf.some(item=>item.type==='null'));
assert.equal(Object.hasOwn(definition('default-writing','result').properties,'Input'),false);
assert.equal(Object.hasOwn(definition('default-reading','result').properties,'Output'),true);
const virtual = path.join(root, 'artifacts/generated-dto-contract.mts');
const options = { strict: true, noUnusedLocals: true, noUnusedParameters: true, noEmit: true,
  target: ts.ScriptTarget.ES2022, module: ts.ModuleKind.NodeNext, moduleResolution: ts.ModuleResolutionKind.NodeNext };
const host = ts.createCompilerHost(options);
const getSource = host.getSourceFile.bind(host);
host.getSourceFile = (file, language, ...rest) => path.resolve(file) === virtual
  ? ts.createSourceFile(file, typedFixture, language, true) : getSource(file, language, ...rest);
host.resolveModuleNames = (names, containing) => names.map(name => name === '@netwiv/desktop'
  ? { resolvedFileName: path.join(root, 'packages/desktop-api/lib/index.d.ts'), extension: ts.Extension.Dts }
  : ts.resolveModuleName(name, containing, options, host).resolvedModule);
const diagnostics = ts.getPreEmitDiagnostics(ts.createProgram([virtual], options, host));
assert.equal(diagnostics.length, 0, diagnostics.map(diagnostic => ts.flattenDiagnosticMessageText(diagnostic.messageText, '\n')).join('\n'));

const sdk = new URL('../../packages/desktop-api/lib/index.js', import.meta.url).href;
const manualJavascript = ts.transpileModule(fs.readFileSync(path.join(directory, 'manual-descriptors.mts'), 'utf8'), { compilerOptions: { module: ts.ModuleKind.ES2022 } }).outputText
  .replace(/from ['"]@netwiv\/desktop['"]/, `from ${JSON.stringify(sdk)}`);
const manual = await import(`data:text/javascript;base64,${Buffer.from(manualJavascript).toString('base64')}`);
assert.deepEqual(manual.manualConstructorArguments({}), {});
assert.deepEqual(manual.manualConstructorArguments({constructor:8}), {constructor:8});
for(const value of [{constructor:'bad'},{constructor:null},{constructor:1.5},{constructor:2147483648},{other:1}])
  assert.throws(()=>manual.manualConstructorArguments(value), TypeError);
assert.deepEqual(manual.manualConstructorArguments(Object.create({constructor:'inherited'})), {});
const javascript = ts.transpileModule(contract.typescript, { compilerOptions: {
  module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022, verbatimModuleSyntax: true } }).outputText;
assert.doesNotMatch(javascript, /@netwiv\/desktop/);
const generated = await import(`data:text/javascript;base64,${Buffer.from(javascript).toString('base64')}`);
const transport = {
  invoke(...args) { assert.equal(this, transport); return args; },
  stream(...args) { return ['stream', ...args]; },
  binary(...args) { return ['binary', ...args]; },
  upload(...args) { return ['upload', ...args]; },
  uploadStream(...args) { return ['uploadStream', ...args]; },
  uploadBinary(...args) { return ['uploadBinary', ...args]; }
};
const commands = generated.createCommands(transport);
const invokeOptions = { signal: new AbortController().signal };
const sourceBytes = [new Uint8Array([1, 2])];
assert.ok(Object.isFrozen(commands));
assert.deepEqual(Object.keys(commands), Object.keys(generated.endpoints));
assert.deepEqual(commands.task(1, invokeOptions), [generated.endpoints.task, 1, invokeOptions]);
assert.deepEqual(commands.stream(true), ['stream', generated.endpoints.stream, true, undefined]);
assert.deepEqual(commands.binary(false), ['binary', generated.endpoints.binary, false, undefined]);
assert.deepEqual(commands.upload(true, sourceBytes, invokeOptions), ['upload', generated.endpoints.upload, true, sourceBytes, invokeOptions]);
for (const [id, kind] of [['scoped.echo', 'uploadBinary'], ['scoped.pieces', 'uploadStream']]) {
  assert.equal(endpoint(id).kind, kind);
  assert.deepEqual(commands[id]({}, sourceBytes, invokeOptions), [kind, generated.endpoints[id], {}, sourceBytes, invokeOptions]);
}
const failure = new Error('transport');
await assert.rejects(generated.createCommands({ ...transport, invoke: async () => { throw failure; } }).task(1), e => e === failure);
for (const id of ['__proto__', 'constructor', 'toString']) {
  assert.equal(Object.hasOwn(commands, id), true);
  assert.equal(commands[id](true)[0], generated.endpoints[id]);
  assert.equal(Object.hasOwn(generated.endpoints, id), true);
  assert.equal(generated.endpoints[id].id, id);
}
assert.equal(Object.getPrototypeOf(generated.endpoints), Object.prototype);
console.log('PASS actual generated DTO JSON matches strict directional TypeScript/schema, explicit context policies, generic tagged unions, direct variants and extension/dictionary keys');
