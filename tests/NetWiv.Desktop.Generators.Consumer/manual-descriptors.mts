import { defineEndpoint } from '@netwiv/desktop';

// Explicit wire declarations accompany manually registered JsonTypeInfo values.
export type ManualMessageWire = { kind: 'text'; text: string };
export type ManualEncodedWire = `encoded:${number}`;
export const manualPolymorphic = defineEndpoint<ManualMessageWire, ManualMessageWire>('manual-polymorphic');
export const manualConverter = defineEndpoint<ManualEncodedWire, ManualEncodedWire>('manual-converter');

// This deliberately broad input needs own-property validation before invocation;
// it does not claim an exact optional constructor:number structural DTO type.
export type ManualConstructorInput = Readonly<Record<string, unknown>>;
export const manualConstructor = defineEndpoint<ManualConstructorInput, { constructor: number }>('manual-constructor');
export function manualConstructorArguments(value: ManualConstructorInput): ManualConstructorInput {
  if (Object.keys(value).some(key => key !== 'constructor')) throw new TypeError('Unknown constructor DTO member.');
  if (!Object.hasOwn(value, 'constructor')) return {};
  const member = value.constructor;
  if (typeof member !== 'number' || !Number.isInteger(member) || member < -2147483648 || member > 2147483647)
    throw new TypeError('Expected an own int32 constructor value.');
  return { constructor: member };
}
