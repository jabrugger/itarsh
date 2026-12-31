# Cómo contribuir / Contributing

## Español

- Para errores, abrí un issue con la versión, la versión de Windows, los pasos y lo que esperabas. Usá nombres y archivos **inventados**: no subas catálogos, documentos ni capturas con datos personales.
- Para cambios grandes, conversalo primero en un issue.
- Antes de un PR: `dotnet test Itarsh.slnx` sin fallos ni advertencias nuevas. Sumá pruebas para el comportamiento que cambies.
- Probá con un catálogo aislado definiendo `ITARSH_CATALOG_PATH`.
- Los textos de la interfaz y la documentación principal están en español.
- Si agregás una dependencia, debe tener licencia compatible con MIT; sumala a `THIRD-PARTY-NOTICES.md` y al «Acerca de».
- Las contribuciones se publican bajo la licencia MIT.

## English

- For bugs, open an issue with the app version, Windows version, steps and expected result. Use **made-up** names and files: do not upload catalogs, documents or screenshots with personal data.
- Discuss large changes in an issue first.
- Before a PR: `dotnet test Itarsh.slnx` must pass with no new warnings. Add tests for behavior you change.
- Test against an isolated catalog by setting `ITARSH_CATALOG_PATH`.
- UI strings and primary documentation are in Spanish; issues and PRs in English are welcome.
- New dependencies must be MIT-compatible; add them to `THIRD-PARTY-NOTICES.md` and the About dialog.
- Contributions are released under the MIT License.
