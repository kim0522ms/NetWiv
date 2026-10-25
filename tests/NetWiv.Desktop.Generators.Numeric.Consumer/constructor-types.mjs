import assert from 'node:assert/strict';

export function constructorTypeAssertions(contract, schema) {
  const type = (id, direction) => {
    const endpoint = schema.endpoints.find(item => item.id === id);
    const name = endpoint[direction].$ref.split('/').at(-1);
    return name;
  };
  const required = type('constructor-required', 'request');
  const ignored = type('constructor-ignored', 'request');
  const unknown = type('constructor-unknown', 'request');
  const unknownOutput = type('constructor-unknown', 'result');
  assert.deepEqual(schema.definitions[required].required, ['constructor']);
  assert.deepEqual(schema.definitions[unknownOutput].required, []);
  assert.equal(schema.definitions[required].properties.constructor.type, 'integer');
  assert.deepEqual(schema.definitions[unknown].properties.constructor, {});
  assert.match(contract.typescript, /"constructor"\?: unknown/);
  return `
// @ts-expect-error inherited Function makes the otherwise valid empty JSON DTO unrepresentable
const unsupportedOptionalConstructor: {constructor?:number} = {}; void unsupportedOptionalConstructor;
const requiredConstructor: ${required} = {constructor: 7}; void requiredConstructor;
// @ts-expect-error a required own numeric wire property cannot be absent
const missingConstructor: ${required} = {}; void missingConstructor;
// @ts-expect-error explicit invalid values must remain errors
const wrongConstructor: ${required} = {constructor: 'bad'}; void wrongConstructor;
const ignoredConstructor: ${ignored} = {}; void ignoredConstructor;
const ignoredPresentConstructor: ${ignored} = {constructor: 'ignored'}; void ignoredPresentConstructor;
const unknownConstructor: ${unknown} = {}; void unknownConstructor;
const unknownOutputConstructor: ${unknownOutput} = {}; void unknownOutputConstructor;
`;
}
