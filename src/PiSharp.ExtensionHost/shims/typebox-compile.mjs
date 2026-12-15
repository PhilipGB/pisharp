import { Check, Errors } from "./typebox-value.mjs";

export class TypeCompiler {
  constructor(schema) { this.schema = schema; }
  Check(value) { return Check(this.schema, value); }
  Errors(value) { return [...Errors(this.schema, value)]; }
}

export function Compile(schema) {
  return new TypeCompiler(schema);
}
export default { Compile, TypeCompiler };
