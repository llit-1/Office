// Tiny JSON-schema builder with validation, in place of zod: zod 4 needs Proxy,
// which Internet Explorer 11 (the panel engine of Excel 2016) does not have.
// Covers exactly what the tool schemas use.

type Json = Record<string, unknown>;
type Check = (value: unknown, path: string) => string | null;

export class Schema {
  constructor(
    readonly json: Json,
    readonly check: Check,
    readonly isOptional = false,
  ) {}

  optional(): Schema {
    return new Schema(this.json, this.check, true);
  }

  describe(description: string): Schema {
    return new Schema({ ...this.json, description }, this.check, this.isOptional);
  }
}

const at = (path: string) => (path ? `${path}: ` : "");
const isPlainObject = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);

export const s = {
  string: () => new Schema({ type: "string" }, (v, p) => (typeof v === "string" ? null : `${at(p)}expected a string`)),

  boolean: () => new Schema({ type: "boolean" }, (v, p) => (typeof v === "boolean" ? null : `${at(p)}expected true or false`)),

  null: () => new Schema({ type: "null" }, (v, p) => (v === null ? null : `${at(p)}expected null`)),

  number: (opts: { int?: boolean; min?: number } = {}) => {
    const json: Json = { type: opts.int ? "integer" : "number" };
    if (opts.min !== undefined) json.minimum = opts.min;
    return new Schema(json, (v, p) => {
      if (typeof v !== "number" || !isFinite(v)) return `${at(p)}expected a number`;
      if (opts.int && (Math.floor(v) !== v || Math.abs(v) > 9007199254740991)) return `${at(p)}expected an integer`;
      if (opts.min !== undefined && v < opts.min) return `${at(p)}must be at least ${opts.min}`;
      return null;
    });
  },

  enum: (values: readonly string[]) =>
    new Schema({ type: "string", enum: values.slice() }, (v, p) =>
      typeof v === "string" && values.indexOf(v) >= 0 ? null : `${at(p)}expected one of ${values.join(", ")}`,
    ),

  array: (item: Schema, opts: { min?: number } = {}) => {
    const json: Json = { type: "array", items: item.json };
    if (opts.min !== undefined) json.minItems = opts.min;
    return new Schema(json, (v, p) => {
      if (!Array.isArray(v)) return `${at(p)}expected an array`;
      if (opts.min !== undefined && v.length < opts.min) return `${at(p)}needs at least ${opts.min} item(s)`;
      for (let i = 0; i < v.length; i++) {
        const err = item.check(v[i], `${p}[${i}]`);
        if (err) return err;
      }
      return null;
    });
  },

  union: (options: Schema[]) =>
    new Schema({ anyOf: options.map((o) => o.json) }, (v, p) =>
      options.some((o) => o.check(v, p) === null) ? null : `${at(p)}value of unexpected type`,
    ),

  /** Strict object: unknown keys are rejected, keys without .optional() are required. */
  object: (shape: Record<string, Schema>) => {
    const keys = Object.keys(shape);
    const properties: Json = {};
    keys.forEach((k) => (properties[k] = shape[k].json));
    const required = keys.filter((k) => !shape[k].isOptional);
    const json: Json = { type: "object", properties, additionalProperties: false };
    if (required.length) json.required = required;
    return new Schema(json, (v, p) => {
      if (!isPlainObject(v)) return `${at(p)}expected an object`;
      for (const k of Object.keys(v)) {
        if (!Object.prototype.hasOwnProperty.call(shape, k)) return `${at(p)}unknown field "${k}"`;
      }
      for (const k of keys) {
        const value = v[k];
        if (value === undefined) {
          if (!shape[k].isOptional) return `${at(p ? `${p}.${k}` : k)}is required`;
          continue;
        }
        const err = shape[k].check(value, p ? `${p}.${k}` : k);
        if (err) return err;
      }
      return null;
    });
  },
};

/** The same object schema without some fields (features this Excel version lacks). */
export function omitFields(schema: Schema, fields: string[]): Schema {
  const props = { ...(schema.json.properties as Json) };
  const shapeless = fields.filter((f) => f in props);
  if (!shapeless.length) return schema;
  shapeless.forEach((f) => delete props[f]);
  const required = (schema.json.required as string[] | undefined)?.filter((k) => fields.indexOf(k) < 0);
  const json: Json = { ...schema.json, properties: props };
  if (required?.length) json.required = required;
  else delete json.required;
  return new Schema(
    json,
    (v, p) => {
      if (isPlainObject(v)) {
        const extra = Object.keys(v).find((k) => fields.indexOf(k) >= 0);
        if (extra) return `${at(p)}"${extra}" is not supported in this Excel version`;
      }
      return schema.check(v, p);
    },
    schema.isOptional,
  );
}
