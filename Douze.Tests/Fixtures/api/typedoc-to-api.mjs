// Writes the JSON of TypeDoc as the data of an API reference:
//   node typedoc-to-api.mjs package-docs.json _data/api.json
import { readFileSync, writeFileSync } from "node:fs";

const [input, output, base = "/api/"] = process.argv.slice(2);
const project = JSON.parse(readFileSync(input, "utf8"));

const typeKinds = { 8: "enum", 32: "variable", 64: "function", 128: "class", 256: "interface", 2097152: "type" };
const lists = { 16: "fields", 512: "constructors", 1024: "properties", 2048: "methods", 262144: "properties" };
const memberKinds = { fields: "field", constructors: "constructor", properties: "property", methods: "method" };

const slug = (text) => text.toLowerCase().replace(/[^a-z0-9._-]+/g, "-");
// Names that differ by their case, or a type and a value with one name, have their own urls: color, color-2.
const unique = (used, name) => {
  let result = name;
  for (let i = 2; used.has(result); i++) result = `${name}-${i}`;
  used.add(result);
  return result;
};
const encode = (text) => text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
const link = (url, html) => (url ? `<a href="${encode(String(url))}">${html}</a>` : html);

// Urls first: a comment or a type links to any item by its TypeDoc id. One page per type, members are its anchors.
const urls = new Map();
const pages = new Set();
const modules = project.children.some((x) => x.kind === 2) ? project.children : [project];

for (const module of modules) {
  module.slug = unique(pages, slug(module.name));
  module.url = `${base}${module.slug}/`;
  for (const item of (module.children ?? []).filter((x) => typeKinds[x.kind])) {
    item.url = `${base}${unique(pages, `${module.slug}.${slug(item.name)}`)}/`;
    [item, ...(item.signatures ?? [])].forEach((x) => urls.set(x.id, item.url));
    const anchors = new Set();
    for (const member of item.children ?? []) {
      member.anchor = unique(anchors, slug(member.name));
      [member, ...(member.signatures ?? [])].forEach((x) => urls.set(x.id, `${item.url}#${member.anchor}`));
    }
  }
}

// A type as [text, url] pieces, written as text in signatures and as HTML with links elsewhere.
function pieces(type) {
  const join = (types, separator) => types.flatMap((x, i) => (i ? [[separator], ...pieces(x)] : pieces(x)));
  switch (type?.type) {
    case undefined: return [["any"]];
    case "array": return [...pieces(type.elementType), ["[]"]];
    case "union": return join(type.types, " | ");
    case "intersection": return join(type.types, " & ");
    case "tuple": return [["["], ...join(type.elements ?? [], ", "), ["]"]];
    case "literal": return [[JSON.stringify(type.value)]];
    case "typeOperator": return [[`${type.operator} `], ...pieces(type.target)];
    case "reference": {
      const name = [type.name, urls.get(type.target)];
      return type.typeArguments?.length ? [name, ["<"], ...join(type.typeArguments, ", "), [">"]] : [name];
    }
    case "reflection": {
      const call = type.declaration.signatures?.[0];
      return call ? [["("], ...parametersOf(call), [") => "], ...pieces(call.type)] : [["object"]];
    }
    default: return [[type.name ?? type.type]];
  }
}

const parametersOf = (signature) =>
  (signature.parameters ?? []).flatMap((x, i) => [[`${i ? ", " : ""}${x.flags.isRest ? "..." : ""}${x.name}${x.flags.isOptional ? "?" : ""}: `], ...pieces(x.type)]);
const text = (parts) => parts.map(([x]) => x).join("");
const reference = (type) => ({ name: text(pieces(type)), html: pieces(type).map(([x, url]) => link(url, encode(x))).join("") });

function html(content) {
  const rendered = (content ?? []).map((part) => {
    if (part.kind === "inline-tag") return link(urls.get(part.target) ?? part.target, `<code>${encode(part.text)}</code>`);
    const fence = /^```(\w*)\n([\s\S]*?)\n```$/.exec(part.text);
    if (fence) return `<pre data-lang="${fence[1] || "ts"}"><code>${encode(fence[2])}</code></pre>`;
    return part.kind === "code" ? `<code>${encode(part.text.replace(/^`|`$/g, ""))}</code>` : encode(part.text);
  });
  return rendered.join("").trim() || undefined;
}

function documentation({ comment }) {
  const block = (tag) => html(comment?.blockTags?.find((x) => x.tag === tag)?.content);
  const deprecated = comment?.blockTags?.find((x) => x.tag === "@deprecated");
  return {
    summary: html(comment?.summary),
    remarks: block("@remarks"),
    example: block("@example"),
    obsolete: deprecated && { message: deprecated.content.map((x) => x.text).join("") },
  };
}

const typeParameters = (item) =>
  (item.typeParameters ?? []).map((x) => ({ name: x.name, constraints: x.type && text(pieces(x.type)), description: html(x.comment?.summary) }));
const generics = (item) => (item.typeParameters?.length ? `<${item.typeParameters.map((x) => x.name).join(", ")}>` : "");

function call(signature) {
  const returns = signature.comment?.blockTags?.find((x) => x.tag === "@returns");
  return {
    typeParameters: typeParameters(signature),
    parameters: (signature.parameters ?? []).map((x) => ({
      name: x.name, type: reference(x.type), defaultValue: x.defaultValue, description: html(x.comment?.summary),
    })),
    returns: signature.kind === 16384 ? undefined : { type: reference(signature.type), description: html(returns?.content) },
  };
}

const callText = (name, signature) => `${name}${generics(signature)}(${text(parametersOf(signature))}): ${text(pieces(signature.type))}`;

// One member per overload.
function members(item, list) {
  return (item.children ?? []).filter((x) => lists[x.kind] === list).flatMap((member) =>
    // An accessor has its type and its comment in its getter or its setter.
    (member.signatures ?? [member.getSignature ?? member.setSignature?.parameters[0] ?? member]).map((x, i) => {
      const common = { kind: memberKinds[list], id: `${item.name}.${member.name}${i ? `-${i + 1}` : ""}`, name: member.name, ...documentation(x) };
      const anchor = i ? `${member.anchor}-${i + 1}` : member.anchor;
      const place = { url: `${item.url}#${anchor}`, anchor };
      if (member.signatures) {
        const name = list === "constructors" ? `new ${item.name}` : member.name;
        const display = `${member.name}(${(x.parameters ?? []).map((p) => p.name).join(", ")})`;
        return { ...common, ...place, displayName: display, signature: callText(name, x), ...call(x) };
      }
      const value = list === "fields" ? text(pieces(x.type)) : x.defaultValue;
      const signature = list === "fields" ? `${x.name} = ${value}`
        : `${member.flags.isReadonly || (member.getSignature && !member.setSignature) ? "readonly " : ""}${member.name}${x.flags.isOptional ? "?" : ""}: ${text(pieces(x.type))}`;
      return { ...common, ...place, signature, type: list === "fields" ? undefined : reference(x.type), value };
    }));
}

function type(module, item) {
  const kind = typeKinds[item.kind];
  const signature = item.signatures?.[0];
  const heads = {
    enum: `enum ${item.name}`,
    variable: `const ${item.name}: ${text(pieces(item.type))}`,
    function: signature && `function ${callText(item.name, signature)}`,
    class: `class ${item.name}${generics(item)}`,
    interface: `interface ${item.name}${generics(item)}`,
    type: `type ${item.name}${generics(item)}${item.type ? ` = ${text(pieces(item.type))}` : ""}`,
  };
  const bases = [["extends", item.extendedTypes], ["implements", item.implementedTypes]]
    .map(([word, types]) => (types?.length ? ` ${word} ${types.map((x) => text(pieces(x))).join(", ")}` : "")).join("");
  return {
    kind, id: `${module.name}.${item.name}`, name: item.name, displayName: `${item.name}${generics(item)}`, url: item.url,
    signature: heads[kind] + bases,
    interfaces: item.implementedTypes?.map(reference), implementations: item.implementedBy?.map(reference), derivedTypes: item.extendedBy?.map(reference),
    typeParameters: typeParameters(item),
    type: kind === "variable" ? reference(item.type) : undefined,
    ...documentation(signature ?? item),
    ...(signature && call(signature)),
    ...Object.fromEntries(Object.keys(memberKinds).map((list) => [list, members(item, list)])),
  };
}

writeFileSync(output, JSON.stringify({
  url: base,
  language: "typescript",
  assemblies: [],
  namespaces: modules.map((module) => ({
    name: module.name, title: `${module.name} module`, url: module.url, ...documentation(module),
    types: (module.children ?? []).filter((x) => x.url).map((x) => type(module, x)),
  })),
}, null, 2) + "\n");
