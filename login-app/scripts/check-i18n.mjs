#!/usr/bin/env node
/**
 * Locale drift guard.
 *
 * i18next falls back to `en` for any key a locale is missing, so a dropped translation is invisible
 * in every way that matters: the app builds, typechecks, lints and renders — it just renders in
 * English for that one string. `oidcErrorGeneric` sat missing from seven of the ten shipped locales
 * for exactly that reason. Nothing in the repository could have told anyone.
 *
 * Five assertions, all of them things a human reviewer will not catch in a 174-key JSON diff:
 *
 *  1. Registration — every locale file on disk is listed in i18n/index.ts and vice versa. That file
 *     is the single source for both i18next resources and every language picker, and hi/af/ar have
 *     already gone missing from the dropdowns once by drifting apart from it.
 *  2. Key parity — each locale's key set equals en's, in both directions. An orphan key is as much
 *     a defect as a missing one: it is either a typo shadowing nothing or a string deleted from en
 *     and left behind everywhere else.
 *  3. Interpolation parity — every {{placeholder}} in an en value appears in the translation.
 *     A dropped {{appName}} does not fail anything at runtime, it just renders a sentence with a
 *     hole in it. (Machine translation drops these routinely.)
 *  4. Non-empty — no locale carries "" for a key, which renders as a blank label.
 *  5. Source coverage — every key the source names literally, in t('key') or <Trans i18nKey="key">,
 *     is in en. t('key', 'English default') renders fine without it, in English in every language,
 *     and the parity checks cannot see a key no locale has. Keys built at run time are not checked.
 *
 * Run: npm run check:i18n
 */
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const SRC_DIR = join(dirname(fileURLToPath(import.meta.url)), '..', 'src');
const I18N_DIR = join(SRC_DIR, 'i18n');
const REFERENCE = 'en';

const problems = [];
const fail = (msg) => problems.push(msg);

// --- locale files on disk -----------------------------------------------------------------------
const files = readdirSync(I18N_DIR)
  .filter((f) => f.endsWith('.json'))
  .map((f) => f.replace(/\.json$/, ''))
  .sort();

if (!files.includes(REFERENCE)) {
  console.error(`check-i18n: no ${REFERENCE}.json in ${I18N_DIR}`);
  process.exit(1);
}

// --- locales registered in index.ts -------------------------------------------------------------
// Deliberately a regex rather than a TS import: this script has to run under plain node with no
// build step, and the shape it reads (`{ code: 'xx', label: '…', resource: xx }`) is stable.
const index = readFileSync(join(I18N_DIR, 'index.ts'), 'utf8');
const registered = [...index.matchAll(/\{\s*code:\s*'([^']+)'/g)].map((m) => m[1]).sort();

for (const code of files) {
  if (!registered.includes(code)) {
    fail(`${code}.json exists but is not registered in i18n/index.ts — it will never be loaded, and no language picker will offer it`);
  }
}
for (const code of registered) {
  if (!files.includes(code)) {
    fail(`i18n/index.ts registers '${code}' but there is no ${code}.json`);
  }
}

// --- parity -------------------------------------------------------------------------------------
const load = (code) => JSON.parse(readFileSync(join(I18N_DIR, `${code}.json`), 'utf8'));
const reference = load(REFERENCE);
const referenceKeys = Object.keys(reference);
const placeholders = (value) =>
  typeof value === 'string' ? [...value.matchAll(/\{\{\s*([\w.]+)\s*\}\}/g)].map((m) => m[1]) : [];

for (const code of files) {
  if (code === REFERENCE) continue;
  const locale = load(code);

  const missing = referenceKeys.filter((k) => !(k in locale));
  const orphan = Object.keys(locale).filter((k) => !(k in reference));
  if (missing.length) fail(`${code}: ${missing.length} key(s) missing vs ${REFERENCE} — ${missing.join(', ')}`);
  if (orphan.length) fail(`${code}: ${orphan.length} key(s) not in ${REFERENCE} — ${orphan.join(', ')}`);

  for (const key of referenceKeys) {
    if (!(key in locale)) continue;

    if (typeof locale[key] !== 'string') {
      fail(`${code}: ${key} is ${typeof locale[key]}, expected a string`);
      continue;
    }
    if (locale[key].trim() === '') {
      fail(`${code}: ${key} is empty`);
      continue;
    }

    const wanted = placeholders(reference[key]);
    const got = placeholders(locale[key]);
    const dropped = wanted.filter((p) => !got.includes(p));
    const invented = got.filter((p) => !wanted.includes(p));
    if (dropped.length) fail(`${code}: ${key} drops interpolation ${dropped.map((p) => `{{${p}}}`).join(', ')}`);
    if (invented.length) fail(`${code}: ${key} introduces interpolation ${invented.map((p) => `{{${p}}}`).join(', ')} that ${REFERENCE} does not have`);
  }
}

// --- keys the source asks for -------------------------------------------------------------------
// A scan rather than a parse, for the same reason as above: CI runs this without an npm install.
const STRING = /'(?:\\.|[^'\\\n])*'|"(?:\\.|[^"\\\n])*"|`(?:\\.|[^`\\])*`/y;

// The arguments after the key, up to the call's closing paren, with string contents blanked so that
// a default text mentioning "count" is not read as an option.
function restOfCall(source, from) {
  let depth = 0;
  let out = '';
  for (let i = from; i < source.length; i++) {
    STRING.lastIndex = i;
    const str = STRING.exec(source);
    if (str) {
      out += `'${'_'.repeat(str[0].length - 2)}'`;
      i += str[0].length - 1;
      continue;
    }
    const c = source[i];
    if ('([{'.includes(c)) depth++;
    else if (')]}'.includes(c) && depth-- === 0) break;
    out += c;
  }
  return out;
}

// Whether en can answer this call. i18next looks up key[_context][_ordinal][_pluralCategory] and
// falls back towards the bare key.
function defined(key, args, rawArgs) {
  const option = (name) => new RegExp(`(?<=[{,]\\s*)${name}(?=\\s*[:,}])`).exec(args);
  const plural = option('count') !== null;
  const type = option('ordinal') ? 'ordinal' : 'cardinal';
  const infix = type === 'ordinal' ? '_ordinal_' : '_';
  const present = (base) =>
    base in reference ||
    (plural && new Intl.PluralRules(REFERENCE, { type }).resolvedOptions().pluralCategories
      .every((category) => `${base}${infix}${category}` in reference));

  if (present(key)) return true;
  const context = option('context');
  if (!context) return false;
  const literal = /^context\s*:\s*(['"`])/.exec(args.slice(context.index));
  if (literal) {
    const start = context.index + literal[0].length;
    return present(`${key}_${rawArgs.slice(start, args.indexOf("'", start))}`);
  }
  // The context is only known at run time: accept any variant of the key.
  return referenceKeys.some((k) => k.startsWith(`${key}_`));
}

const sources = readdirSync(SRC_DIR, { recursive: true })
  .filter((f) => /\.tsx?$/.test(f) && !/\.test\.tsx?$/.test(f))
  .sort();
const absent = new Map();

for (const file of sources) {
  // Comments are dropped only where they start a line or a JSX brace; newlines are kept so that
  // line numbers stay right.
  const source = readFileSync(join(SRC_DIR, file), 'utf8')
    .replace(/(?<=^[ \t]*|\{)\/\*[\s\S]*?\*\//gm, (m) => m.replace(/[^\n]/g, ''))
    .replace(/^[ \t]*\/\/.*$/gm, '');

  for (const match of source.matchAll(/(?:(?<![\w$])t(?:\?\.)?\(|\bi18nKey=\{?)\s*(?=['"`])/g)) {
    STRING.lastIndex = match.index + match[0].length;
    const literal = STRING.exec(source);
    if (!literal) continue;
    const key = literal[0].slice(1, -1);
    if (literal[0][0] === '`' && key.includes('${')) continue;

    const isCall = match[0].includes('(');
    const args = isCall ? restOfCall(source, STRING.lastIndex) : '';
    const rawArgs = source.slice(literal.index + literal[0].length).slice(0, args.length);
    if (defined(key, args, rawArgs)) continue;

    const line = source.slice(0, match.index).split('\n').length;
    absent.set(key, [...(absent.get(key) ?? []), `src/${file.replaceAll('\\', '/')}:${line}`]);
  }
}

for (const [key, sites] of [...absent].sort(([a], [b]) => a.localeCompare(b))) {
  fail(`${key} is used in the source but is not in ${REFERENCE}.json — ${sites.join(', ')}`);
}

if (problems.length) {
  console.error(`check-i18n: ${problems.length} problem(s)\n`);
  for (const p of problems) console.error(`  ${p}`);
  console.error(`\nEvery key the source names must be in ${REFERENCE}.json, and every locale must carry the same key set. i18next silently falls back to ${REFERENCE}, so a missing key ships as untranslated English rather than as an error.`);
  process.exit(1);
}

console.log(`check-i18n: ${files.length} locales, ${referenceKeys.length} keys each, every literal key in the source present — no drift.`);
