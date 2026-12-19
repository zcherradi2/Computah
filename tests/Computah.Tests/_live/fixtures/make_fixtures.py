"""The image scorer's projects: the same small page ("Volta") made the way each kind of project makes it, each a git
repository on its own dev server. Run: python make_fixtures.py <dir> [type ...]   (no types: all of them)

Every fixture shows, in this order: a nav ("Accueil", "Chantiers"), a logo <img alt="Logo Volta">, an <h1>
"Tableau de bord", a subtitle <p class="sub"> "Vue d'ensemble", a <button class="export"> "Exporter", a Card component
given the title "Coûts" (and the value "412 €"), three site cards from a data list ("Lyon Part-Dieu", "Grenoble
Europole", "Annecy Centre"), a footer <p class="foot"> "© Volta". Where a kind has no components or data, the same
markup is written out (the scorer knows which parts are which kind of edit).
"""
import json, os, subprocess, sys, shutil

SITES = ["Lyon Part-Dieu", "Grenoble Europole", "Annecy Centre"]
LOGO = "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='28' height='28'%3E%3Ccircle cx='14' cy='14' r='12' fill='%232563eb'/%3E%3C/svg%3E"
CSS = """body { font-family: Segoe UI, sans-serif; margin: 0; background: #f6f7fb; color: #1f2937; }
.top { display: flex; align-items: center; gap: 16px; padding: 12px 24px; background: #fff; border-bottom: 1px solid #e5e7eb; position: sticky; top: 0; }
.top nav { display: flex; gap: 12px; }
main { padding: 24px; }
.sub { color: #6b7280; }
.export { background: #2563eb; color: #fff; border: 0; border-radius: 6px; padding: 6px 12px; }
.card { background: #fff; border: 1px solid #e5e7eb; border-radius: 8px; padding: 12px; margin: 8px 0; }
.sites { display: grid; grid-template-columns: repeat(3, 1fr); gap: 12px; }
.foot { color: #9ca3af; padding: 24px; }
"""

def W(root, rel, text):
    p = os.path.join(root, rel.replace("/", os.sep))
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as f: f.write(text)

def pkg(root, deps, dev, scripts, extra=None):
    j = {"name": "volta-" + os.path.basename(root), "private": True, "version": "0.0.1", "type": "module", "scripts": scripts, "dependencies": deps, "devDependencies": dev}
    if extra: j.update(extra)
    W(root, "package.json", json.dumps(j, indent=2) + "\n")

GITIGNORE = "node_modules\ndist\nbuild\n.angular\n.next\n.nuxt\n.output\n.svelte-kit\n.astro\nbin\nobj\n__pycache__\n*.pyc\n"

# ---------- JavaScript, components ----------

def react(r):
    pkg(r, {"react": "^19.0.0", "react-dom": "^19.0.0"}, {"vite": "^6.0.0", "@vitejs/plugin-react": "^4.3.0", "typescript": "^5.6.0"}, {"dev": "vite"})
    W(r, "vite.config.ts", "import { defineConfig } from 'vite';\nimport react from '@vitejs/plugin-react';\nexport default defineConfig({ plugins: [react()] });\n")
    W(r, "index.html", '<!doctype html>\n<html lang="fr">\n  <head><meta charset="UTF-8" /><title>Volta</title></head>\n  <body>\n    <div id="root"></div>\n    <script type="module" src="/src/main.tsx"></script>\n  </body>\n</html>\n')
    W(r, "src/main.tsx", "import { createRoot } from 'react-dom/client';\nimport App from './App';\nimport './app.css';\ncreateRoot(document.getElementById('root')!).render(<App />);\n")
    W(r, "src/data.ts", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/Card.tsx", "type Props = { title: string; value: string };\n\nexport default function Card({ title, value }: Props) {\n  return (\n    <div className=\"card\">\n      <h3>{title}</h3>\n      <b>{value}</b>\n    </div>\n  );\n}\n")
    W(r, "src/App.tsx", f"""import {{ useState }} from 'react';
import Card from './Card';
import {{ SITES }} from './data';

export default function App() {{
  const [n] = useState<number>(0);
  return (
    <>
      <header className="top">
        <img src="{LOGO}" alt="Logo Volta" />
        <nav>
          <a href="/">Accueil</a>
          <a href="/chantiers">Chantiers</a>
        </nav>
      </header>
      <main>
        <h1>Tableau de bord</h1>
        <p className="sub">Vue d'ensemble</p>
        <button className="export">Exporter</button>
        <Card title="Coûts" value="412 €" />
        <div className="sites">
          {{SITES.map(s => <div className="card site" key={{s.name}}><h3>{{s.name}}</h3></div>)}}
        </div>
      </main>
      <p className="foot">© Volta{{n > 0 ? '' : ''}}</p>
    </>
  );
}}
""")
    W(r, "src/app.css", CSS)

def vue(r):
    pkg(r, {"vue": "^3.5.0"}, {"vite": "^6.0.0", "@vitejs/plugin-vue": "^5.2.0"}, {"dev": "vite"})
    W(r, "vite.config.js", "import { defineConfig } from 'vite';\nimport vue from '@vitejs/plugin-vue';\nexport default defineConfig({ plugins: [vue()] });\n")
    W(r, "index.html", '<!doctype html>\n<html lang="fr">\n  <head><meta charset="UTF-8" /><title>Volta</title></head>\n  <body>\n    <div id="app"></div>\n    <script type="module" src="/src/main.js"></script>\n  </body>\n</html>\n')
    W(r, "src/main.js", "import { createApp } from 'vue';\nimport App from './App.vue';\nimport './app.css';\ncreateApp(App).mount('#app');\n")
    W(r, "src/data.js", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/Card.vue", "<script setup>\ndefineProps({ title: String, value: String });\n</script>\n\n<template>\n  <div class=\"card\">\n    <h3>{{ title }}</h3>\n    <b>{{ value }}</b>\n  </div>\n</template>\n")
    W(r, "src/App.vue", f"""<script setup>
import Card from './Card.vue';
import {{ SITES }} from './data.js';
</script>

<template>
  <header class="top">
    <img src="{LOGO}" alt="Logo Volta" />
    <nav>
      <a href="/">Accueil</a>
      <a href="/chantiers">Chantiers</a>
    </nav>
  </header>
  <main>
    <h1>Tableau de bord</h1>
    <p class="sub">Vue d'ensemble</p>
    <button class="export">Exporter</button>
    <Card title="Coûts" value="412 €" />
    <div class="sites">
      <div class="card site" v-for="s in SITES" :key="s.name"><h3>{{{{ s.name }}}}</h3></div>
    </div>
  </main>
  <p class="foot">© Volta</p>
</template>
""")
    W(r, "src/app.css", CSS)

def svelte(r):
    pkg(r, {}, {"vite": "^6.0.0", "svelte": "^5.0.0", "@sveltejs/vite-plugin-svelte": "^5.0.0"}, {"dev": "vite"})
    W(r, "vite.config.js", "import { defineConfig } from 'vite';\nimport { svelte } from '@sveltejs/vite-plugin-svelte';\nexport default defineConfig({ plugins: [svelte()] });\n")
    W(r, "index.html", '<!doctype html>\n<html lang="fr">\n  <head><meta charset="UTF-8" /><title>Volta</title></head>\n  <body>\n    <div id="app"></div>\n    <script type="module" src="/src/main.js"></script>\n  </body>\n</html>\n')
    W(r, "src/main.js", "import { mount } from 'svelte';\nimport App from './App.svelte';\nimport './app.css';\nmount(App, { target: document.getElementById('app') });\n")
    W(r, "src/data.js", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/Card.svelte", "<script>\n  let { title, value } = $props();\n</script>\n\n<div class=\"card\">\n  <h3>{title}</h3>\n  <b>{value}</b>\n</div>\n")
    W(r, "src/App.svelte", f"""<script>
  import Card from './Card.svelte';
  import {{ SITES }} from './data.js';
</script>

<header class="top">
  <img src="{LOGO}" alt="Logo Volta" />
  <nav>
    <a href="/">Accueil</a>
    <a href="/chantiers">Chantiers</a>
  </nav>
</header>
<main>
  <h1>Tableau de bord</h1>
  <p class="sub">Vue d'ensemble</p>
  <button class="export">Exporter</button>
  <Card title="Coûts" value="412 €" />
  <div class="sites">
    {{#each SITES as s (s.name)}}<div class="card site"><h3>{{s.name}}</h3></div>{{/each}}
  </div>
</main>
<p class="foot">© Volta</p>
""")
    W(r, "src/app.css", CSS)

def vanilla(r):
    pkg(r, {}, {"vite": "^6.0.0"}, {"dev": "vite"})
    W(r, "index.html", f"""<!doctype html>
<html lang="fr">
  <head><meta charset="UTF-8" /><title>Volta</title><link rel="stylesheet" href="/src/app.css" /></head>
  <body>
    <header class="top">
      <img src="{LOGO}" alt="Logo Volta" />
      <nav>
        <a href="/">Accueil</a>
        <a href="/chantiers">Chantiers</a>
      </nav>
    </header>
    <main>
      <h1>Tableau de bord</h1>
      <p class="sub">Vue d'ensemble</p>
      <button class="export">Exporter</button>
      <div class="card"><h3>Coûts</h3><b>412 €</b></div>
      <div class="sites" id="sites"></div>
    </main>
    <p class="foot">© Volta</p>
    <script type="module" src="/src/main.js"></script>
  </body>
</html>
""")
    W(r, "src/main.js", "const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\ndocument.getElementById('sites').innerHTML = SITES.map(s => `<div class=\"card site\"><h3>${s.name}</h3></div>`).join('');\n")
    W(r, "src/app.css", CSS)

def nextjs(r):
    pkg(r, {"next": "^15.1.0", "react": "^19.0.0", "react-dom": "^19.0.0"}, {"typescript": "^5.6.0", "@types/react": "^19.0.0", "@types/node": "^22.0.0"}, {"dev": "next dev"}, {"type": None})
    j = json.load(open(os.path.join(r, "package.json"))); j.pop("type"); W(r, "package.json", json.dumps(j, indent=2) + "\n")
    W(r, "tsconfig.json", json.dumps({"compilerOptions": {"target": "ES2017", "lib": ["dom", "dom.iterable", "esnext"], "allowJs": True, "skipLibCheck": True, "strict": False, "noEmit": True, "esModuleInterop": True, "module": "esnext", "moduleResolution": "bundler", "resolveJsonModule": True, "isolatedModules": True, "jsx": "preserve", "incremental": True, "plugins": [{"name": "next"}]}, "include": ["next-env.d.ts", "**/*.ts", "**/*.tsx"], "exclude": ["node_modules"]}, indent=2))
    W(r, "app/layout.tsx", "import './app.css';\n\nexport default function RootLayout({ children }: { children: React.ReactNode }) {\n  return (\n    <html lang=\"fr\">\n      <body>{children}</body>\n    </html>\n  );\n}\n")
    W(r, "app/data.ts", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "app/Card.tsx", "type Props = { title: string; value: string };\n\nexport default function Card({ title, value }: Props) {\n  return (\n    <div className=\"card\">\n      <h3>{title}</h3>\n      <b>{value}</b>\n    </div>\n  );\n}\n")
    W(r, "app/page.tsx", f"""import Card from './Card';
import {{ SITES }} from './data';

export default function Page() {{
  return (
    <>
      <header className="top">
        <img src="{LOGO}" alt="Logo Volta" />
        <nav>
          <a href="/">Accueil</a>
          <a href="/chantiers">Chantiers</a>
        </nav>
      </header>
      <main>
        <h1>Tableau de bord</h1>
        <p className="sub">Vue d'ensemble</p>
        <button className="export">Exporter</button>
        <Card title="Coûts" value="412 €" />
        <div className="sites">
          {{SITES.map(s => <div className="card site" key={{s.name}}><h3>{{s.name}}</h3></div>)}}
        </div>
      </main>
      <p className="foot">© Volta</p>
    </>
  );
}}
""")
    W(r, "app/app.css", CSS)

def nuxt(r):
    pkg(r, {"nuxt": "^3.15.0", "vue": "^3.5.0"}, {}, {"dev": "nuxt dev"})
    W(r, "nuxt.config.ts", "export default defineNuxtConfig({ devtools: { enabled: false }, css: ['~/assets/app.css'], telemetry: false });\n")
    W(r, "utils/data.ts", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "components/Card.vue", "<script setup>\ndefineProps({ title: String, value: String });\n</script>\n\n<template>\n  <div class=\"card\">\n    <h3>{{ title }}</h3>\n    <b>{{ value }}</b>\n  </div>\n</template>\n")
    W(r, "app.vue", f"""<script setup>
import {{ SITES }} from '~/utils/data';
</script>

<template>
  <div>
    <header class="top">
      <img src="{LOGO}" alt="Logo Volta" />
      <nav>
        <a href="/">Accueil</a>
        <a href="/chantiers">Chantiers</a>
      </nav>
    </header>
    <main>
      <h1>Tableau de bord</h1>
      <p class="sub">Vue d'ensemble</p>
      <button class="export">Exporter</button>
      <Card title="Coûts" value="412 €" />
      <div class="sites">
        <div class="card site" v-for="s in SITES" :key="s.name"><h3>{{{{ s.name }}}}</h3></div>
      </div>
    </main>
    <p class="foot">© Volta</p>
  </div>
</template>
""")
    W(r, "assets/app.css", CSS)

def astro(r):
    pkg(r, {"astro": "^5.1.0"}, {}, {"dev": "astro dev"})
    W(r, "astro.config.mjs", "import { defineConfig } from 'astro/config';\nexport default defineConfig({ devToolbar: { enabled: false } });\n")
    W(r, "src/data.ts", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/components/Card.astro", "---\nconst { title, value } = Astro.props;\n---\n<div class=\"card\">\n  <h3>{title}</h3>\n  <b>{value}</b>\n</div>\n")
    W(r, "src/pages/index.astro", f"""---
import Card from '../components/Card.astro';
import {{ SITES }} from '../data';
import '../app.css';
---
<html lang="fr">
  <head><meta charset="UTF-8" /><title>Volta</title></head>
  <body>
    <header class="top">
      <img src="{LOGO}" alt="Logo Volta" />
      <nav>
        <a href="/">Accueil</a>
        <a href="/chantiers">Chantiers</a>
      </nav>
    </header>
    <main>
      <h1>Tableau de bord</h1>
      <p class="sub">Vue d'ensemble</p>
      <button class="export">Exporter</button>
      <Card title="Coûts" value="412 €" />
      <div class="sites">
        {{SITES.map(s => <div class="card site"><h3>{{s.name}}</h3></div>)}}
      </div>
    </main>
    <p class="foot">© Volta</p>
  </body>
</html>
""")
    W(r, "src/app.css", CSS)

def sveltekit(r):
    pkg(r, {}, {"@sveltejs/kit": "^2.15.0", "@sveltejs/adapter-auto": "^3.3.0", "@sveltejs/vite-plugin-svelte": "^5.0.0", "svelte": "^5.0.0", "vite": "^6.0.0"}, {"dev": "vite dev"})
    W(r, "svelte.config.js", "import adapter from '@sveltejs/adapter-auto';\nexport default { kit: { adapter: adapter() } };\n")
    W(r, "vite.config.js", "import { sveltekit } from '@sveltejs/kit/vite';\nimport { defineConfig } from 'vite';\nexport default defineConfig({ plugins: [sveltekit()] });\n")
    W(r, "src/app.html", '<!doctype html>\n<html lang="fr">\n  <head><meta charset="utf-8" />%sveltekit.head%</head>\n  <body><div style="display: contents">%sveltekit.body%</div></body>\n</html>\n')
    W(r, "src/lib/data.js", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/lib/Card.svelte", "<script>\n  let { title, value } = $props();\n</script>\n\n<div class=\"card\">\n  <h3>{title}</h3>\n  <b>{value}</b>\n</div>\n")
    W(r, "src/routes/+layout.svelte", "<script>\n  import '../app.css';\n  let { children } = $props();\n</script>\n\n{@render children()}\n")
    W(r, "src/routes/+page.svelte", f"""<script>
  import Card from '$lib/Card.svelte';
  import {{ SITES }} from '$lib/data.js';
</script>

<header class="top">
  <img src="{LOGO}" alt="Logo Volta" />
  <nav>
    <a href="/">Accueil</a>
    <a href="/chantiers">Chantiers</a>
  </nav>
</header>
<main>
  <h1>Tableau de bord</h1>
  <p class="sub">Vue d'ensemble</p>
  <button class="export">Exporter</button>
  <Card title="Coûts" value="412 €" />
  <div class="sites">
    {{#each SITES as s (s.name)}}<div class="card site"><h3>{{s.name}}</h3></div>{{/each}}
  </div>
</main>
<p class="foot">© Volta</p>
""")
    W(r, "src/app.css", CSS)

def angular(r):
    pkg(r, {"@angular/common": "^19.0.0", "@angular/compiler": "^19.0.0", "@angular/core": "^19.0.0", "@angular/platform-browser": "^19.0.0", "rxjs": "^7.8.0", "tslib": "^2.6.0", "zone.js": "^0.15.0"},
        {"@angular/build": "^19.0.0", "@angular/cli": "^19.0.0", "@angular/compiler-cli": "^19.0.0", "typescript": "~5.6.0"}, {"start": "ng serve"})
    W(r, "angular.json", json.dumps({"$schema": "./node_modules/@angular/cli/lib/config/schema.json", "version": 1, "newProjectRoot": "projects", "cli": {"analytics": False},
        "projects": {"volta": {"projectType": "application", "root": "", "sourceRoot": "src", "architect": {
            "build": {"builder": "@angular/build:application", "options": {"outputPath": "dist/volta", "index": "src/index.html", "browser": "src/main.ts", "polyfills": ["zone.js"], "tsConfig": "tsconfig.json", "styles": ["src/styles.css"]},
                      "configurations": {"development": {"optimization": False, "extractLicenses": False, "sourceMap": True}}, "defaultConfiguration": "development"},
            "serve": {"builder": "@angular/build:dev-server", "configurations": {"development": {"buildTarget": "volta:build:development"}}, "defaultConfiguration": "development"}}}}}, indent=2))
    W(r, "tsconfig.json", json.dumps({"compilerOptions": {"strict": False, "skipLibCheck": True, "experimentalDecorators": True, "moduleResolution": "bundler", "target": "ES2022", "module": "ES2022", "lib": ["ES2022", "dom"]}, "files": ["src/main.ts"]}, indent=2))
    W(r, "src/index.html", '<!doctype html>\n<html lang="fr">\n<head><meta charset="utf-8"><title>Volta</title><base href="/"></head>\n<body><app-root></app-root></body>\n</html>\n')
    W(r, "src/styles.css", CSS)
    W(r, "src/main.ts", "import { bootstrapApplication } from '@angular/platform-browser';\nimport { App } from './app/app';\nbootstrapApplication(App).catch(e => console.error(e));\n")
    W(r, "src/app/data.ts", "export const SITES = [\n" + "".join(f"  {{ name: '{s}' }},\n" for s in SITES) + "];\n")
    W(r, "src/app/card.ts", "import { Component, Input } from '@angular/core';\n\n@Component({\n  selector: 'app-card',\n  template: `\n    <div class=\"card\">\n      <h3>{{ title }}</h3>\n      <b>{{ value }}</b>\n    </div>\n  `,\n})\nexport class Card {\n  @Input() title = '';\n  @Input() value = '';\n}\n")
    W(r, "src/app/app.ts", f"""import {{ Component }} from '@angular/core';
import {{ Card }} from './card';
import {{ SITES }} from './data';

@Component({{
  selector: 'app-root',
  imports: [Card],
  template: `
    <header class="top">
      <img src="{LOGO}" alt="Logo Volta" />
      <nav>
        <a href="/">Accueil</a>
        <a href="/chantiers">Chantiers</a>
      </nav>
    </header>
    <main>
      <h1>Tableau de bord</h1>
      <p class="sub">Vue d'ensemble</p>
      <button class="export">Exporter</button>
      <app-card title="Coûts" value="412 €"></app-card>
      <div class="sites">
        @for (s of sites; track s.name) {{<div class="card site"><h3>{{{{ s.name }}}}</h3></div>}}
      </div>
    </main>
    <p class="foot">© Volta</p>
  `,
}})
export class App {{
  sites = SITES;
}}
""")

# ---------- servers that render the page (no components in the browser) ----------

STATIC_BODY = f"""  <header class="top">
    <img src="{LOGO}" alt="Logo Volta" />
    <nav>
      <a href="/">Accueil</a>
      <a href="/chantiers">Chantiers</a>
    </nav>
  </header>
  <main>
    <h1>Tableau de bord</h1>
    <p class="sub">Vue d'ensemble</p>
    <button class="export">Exporter</button>
    <div class="card"><h3>Coûts</h3><b>412 €</b></div>
    <div class="sites">
{"".join(f'      <div class="card site"><h3>{s}</h3></div>' + chr(10) for s in SITES)}    </div>
  </main>
  <p class="foot">© Volta</p>
"""

def static(r):
    W(r, "index.html", f'<!doctype html>\n<html lang="fr">\n<head><meta charset="utf-8"><title>Volta</title><link rel="stylesheet" href="app.css"></head>\n<body>\n{STATIC_BODY}</body>\n</html>\n')
    W(r, "app.css", CSS)

def aspnet(r):
    W(r, "Volta.Web.csproj", '<Project Sdk="Microsoft.NET.Sdk.Web">\n  <PropertyGroup>\n    <TargetFramework>net9.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n')
    W(r, "Program.cs", "var app = WebApplication.CreateBuilder(args).Build();\napp.UseDefaultFiles();\napp.UseStaticFiles();\napp.Run();\n")
    W(r, "wwwroot/index.html", f'<!doctype html>\n<html lang="fr">\n<head><meta charset="utf-8"><title>Volta</title><link rel="stylesheet" href="app.css"></head>\n<body>\n{STATIC_BODY}</body>\n</html>\n')
    W(r, "wwwroot/app.css", CSS)

def razor(r):
    W(r, "Volta.Razor.csproj", '<Project Sdk="Microsoft.NET.Sdk.Web">\n  <PropertyGroup>\n    <TargetFramework>net9.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n')
    W(r, "Program.cs", "var b = WebApplication.CreateBuilder(args);\nb.Services.AddRazorPages();\nvar app = b.Build();\napp.UseStaticFiles();\napp.MapRazorPages();\napp.Run();\n")
    W(r, "Data.cs", "public static class Data\n{\n    public static readonly string[] Sites = { " + ", ".join(f'"{s}"' for s in SITES) + " };\n}\n")
    W(r, "Pages/_ViewImports.cshtml", "@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n")
    W(r, "Pages/Shared/_Card.cshtml", "@model (string Title, string Value)\n<div class=\"card\">\n    <h3>@Model.Title</h3>\n    <b>@Model.Value</b>\n</div>\n")
    W(r, "Pages/Index.cshtml", f"""@page
<!doctype html>
<html lang="fr">
<head><meta charset="utf-8"><title>Volta</title><link rel="stylesheet" href="~/app.css"></head>
<body>
  <header class="top">
    <img src="{LOGO}" alt="Logo Volta" />
    <nav>
      <a href="/">Accueil</a>
      <a href="/chantiers">Chantiers</a>
    </nav>
  </header>
  <main>
    <h1>Tableau de bord</h1>
    <p class="sub">Vue d'ensemble</p>
    <button class="export">Exporter</button>
    <partial name="_Card" model='("Coûts", "412 €")' />
    <div class="sites">
      @foreach (var s in Data.Sites)
      {{
        <div class="card site"><h3>@s</h3></div>
      }}
    </div>
  </main>
  <p class="foot">© Volta</p>
</body>
</html>
""")
    W(r, "wwwroot/app.css", CSS)

def blazor(r):
    W(r, "Volta.Blazor.csproj", '<Project Sdk="Microsoft.NET.Sdk.Web">\n  <PropertyGroup>\n    <TargetFramework>net9.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n')
    W(r, "Program.cs", "using Volta.Blazor.Components;\nvar b = WebApplication.CreateBuilder(args);\nb.Services.AddRazorComponents();\nvar app = b.Build();\napp.UseStaticFiles();\napp.UseAntiforgery();\napp.MapRazorComponents<App>();\napp.Run();\n")
    W(r, "Components/_Imports.razor", "@using Microsoft.AspNetCore.Components.Web\n@using Volta.Blazor.Components\n")
    W(r, "Components/Data.cs", "namespace Volta.Blazor.Components;\npublic static class Data\n{\n    public static readonly string[] Sites = { " + ", ".join(f'"{s}"' for s in SITES) + " };\n}\n")
    W(r, "Components/Card.razor", "<div class=\"card\">\n    <h3>@Title</h3>\n    <b>@Value</b>\n</div>\n\n@code {\n    [Parameter] public string Title { get; set; } = \"\";\n    [Parameter] public string Value { get; set; } = \"\";\n}\n")
    W(r, "Components/App.razor", f"""<!doctype html>
<html lang="fr">
<head><meta charset="utf-8"><title>Volta</title><base href="/" /><link rel="stylesheet" href="app.css" /></head>
<body>
  <Home />
</body>
</html>
""")
    W(r, "Components/Home.razor", f"""@page "/"
<header class="top">
  <img src="{LOGO}" alt="Logo Volta" />
  <nav>
    <a href="/">Accueil</a>
    <a href="/chantiers">Chantiers</a>
  </nav>
</header>
<main>
  <h1>Tableau de bord</h1>
  <p class="sub">Vue d'ensemble</p>
  <button class="export">Exporter</button>
  <Card Title="Coûts" Value="412 €" />
  <div class="sites">
    @foreach (var s in Data.Sites)
    {{
      <div class="card site"><h3>@s</h3></div>
    }}
  </div>
</main>
<p class="foot">© Volta</p>
""")
    W(r, "wwwroot/app.css", CSS)

JINJA = f"""<!doctype html>
<html lang="fr">
<head><meta charset="utf-8"><title>Volta</title><link rel="stylesheet" href="{{{{ css }}}}"></head>
<body>
  <header class="top">
    <img src="{LOGO}" alt="Logo Volta" />
    <nav>
      <a href="/">Accueil</a>
      <a href="/chantiers">Chantiers</a>
    </nav>
  </header>
  <main>
    <h1>Tableau de bord</h1>
    <p class="sub">Vue d'ensemble</p>
    <button class="export">Exporter</button>
    {{% include "card.html" %}}
    <div class="sites">
      {{% for s in sites %}}<div class="card site"><h3>{{{{ s }}}}</h3></div>{{% endfor %}}
    </div>
  </main>
  <p class="foot">© Volta</p>
</body>
</html>
"""

def flask(r):
    W(r, "app.py", "from flask import Flask, render_template\n\napp = Flask(__name__)\nSITES = [" + ", ".join(f'"{s}"' for s in SITES) + "]\n\n\n@app.route('/')\ndef index():\n    return render_template('index.html', sites=SITES, css='/static/app.css', title='Coûts', value='412 €')\n")
    W(r, "templates/index.html", JINJA)
    W(r, "templates/card.html", "<div class=\"card\"><h3>{{ title }}</h3><b>{{ value }}</b></div>\n")
    W(r, "static/app.css", CSS)

def django(r):
    W(r, "manage.py", "import os, sys\nif __name__ == '__main__':\n    os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'volta.settings')\n    from django.core.management import execute_from_command_line\n    execute_from_command_line(sys.argv)\n")
    W(r, "volta/__init__.py", "")
    W(r, "volta/settings.py", "from pathlib import Path\nBASE_DIR = Path(__file__).resolve().parent.parent\nSECRET_KEY = 'dev-only'\nDEBUG = True\nALLOWED_HOSTS = ['*']\nINSTALLED_APPS = ['django.contrib.staticfiles']\nROOT_URLCONF = 'volta.urls'\nTEMPLATES = [{'BACKEND': 'django.template.backends.django.DjangoTemplates', 'DIRS': [BASE_DIR / 'templates'], 'APP_DIRS': False, 'OPTIONS': {}}]\nSTATIC_URL = '/static/'\nSTATICFILES_DIRS = [BASE_DIR / 'static']\nDATABASES = {}\n")
    W(r, "volta/urls.py", "from django.urls import path\nfrom django.shortcuts import render\n\nSITES = [" + ", ".join(f'"{s}"' for s in SITES) + "]\n\n\ndef index(request):\n    return render(request, 'index.html', {'sites': SITES, 'css': '/static/app.css', 'title': 'Coûts', 'value': '412 €'})\n\n\nurlpatterns = [path('', index)]\n")
    W(r, "templates/index.html", JINJA)
    W(r, "templates/card.html", "<div class=\"card\"><h3>{{ title }}</h3><b>{{ value }}</b></div>\n")
    W(r, "static/app.css", CSS)

def php(r):
    W(r, "data.php", "<?php\n$SITES = [" + ", ".join(f"'{s}'" for s in SITES) + "];\n")
    W(r, "card.php", "<div class=\"card\"><h3><?= $title ?></h3><b><?= $value ?></b></div>\n")
    W(r, "index.php", f"""<?php require 'data.php'; ?>
<!doctype html>
<html lang="fr">
<head><meta charset="utf-8"><title>Volta</title><link rel="stylesheet" href="app.css"></head>
<body>
  <header class="top">
    <img src="{LOGO}" alt="Logo Volta" />
    <nav>
      <a href="/">Accueil</a>
      <a href="/chantiers">Chantiers</a>
    </nav>
  </header>
  <main>
    <h1>Tableau de bord</h1>
    <p class="sub">Vue d'ensemble</p>
    <button class="export">Exporter</button>
    <?php $title = 'Coûts'; $value = '412 €'; include 'card.php'; ?>
    <div class="sites">
      <?php foreach ($SITES as $s): ?><div class="card site"><h3><?= $s ?></h3></div><?php endforeach; ?>
    </div>
  </main>
  <p class="foot">© Volta</p>
</body>
</html>
""")
    W(r, "app.css", CSS)

TYPES = {"react": react, "vue": vue, "svelte": svelte, "vanilla": vanilla, "next": nextjs, "nuxt": nuxt, "astro": astro, "sveltekit": sveltekit, "angular": angular,
         "static": static, "aspnet": aspnet, "razor": razor, "blazor": blazor, "flask": flask, "django": django, "php": php}

def make(base, t):
    r = os.path.join(base, t)
    if os.path.isdir(os.path.join(r, ".git")):
        print(f"{t}: there"); return
    os.makedirs(r, exist_ok=True)
    TYPES[t](r)
    W(r, ".gitignore", GITIGNORE)
    if os.path.exists(os.path.join(r, "package.json")):
        print(f"{t}: npm install…", flush=True)
        p = subprocess.run("npm install --no-audit --no-fund --legacy-peer-deps --loglevel=error", cwd=r, shell=True, capture_output=True, text=True)
        if p.returncode != 0: print(p.stdout[-800:], p.stderr[-800:]); return
    for c in ("git init -q", "git add -A", "git -c user.name=fixture -c user.email=fixture@localhost commit -qm fixture"):
        subprocess.run(c, cwd=r, shell=True, check=True)
    print(f"{t}: made")

if __name__ == "__main__":
    base = sys.argv[1]; os.makedirs(base, exist_ok=True)
    for t in (sys.argv[2:] or list(TYPES)): make(base, t)
