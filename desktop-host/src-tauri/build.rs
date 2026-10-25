fn main() {
    tauri_build::build();

    // ------------------------------------------------------------------
    // Workarounds de toolchain windows-gnu (x86_64-pc-windows-gnu):
    //
    // 1) O tauri-winres embute o manifest (Common-Controls v6) apenas nos
    //    *bins* (`rustc-link-arg-bins`). Os binarios de teste de integracao
    //    ficam sem manifest e falham no loader com STATUS_ENTRYPOINT_NOT_FOUND
    //    (a comctl32 v5 padrao nao exporta TaskDialogIndirect, usada por
    //    tao/muda). Compilamos o mesmo manifest com windres e aplicamos apenas
    //    aos alvos de teste (`rustc-link-arg-tests`).
    //
    // 2) O tauri-build copia WebView2Loader.dll apenas para a raiz de
    //    <target>/<profile>/; os exes de teste rodam em .../deps e nao o
    //    encontram (o diretorio do exe e o primeiro na busca de DLLs).
    // ------------------------------------------------------------------
    #[cfg(all(windows, target_env = "gnu"))]
    {
        if let Ok(out_dir_s) = std::env::var("OUT_DIR") {
            let out_dir = std::path::PathBuf::from(out_dir_s);

            // (1) Manifest Common-Controls v6 para os binarios de teste.
            const MANIFEST_XML: &str = r#"<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
  <dependency>
    <dependentAssembly>
      <assemblyIdentity
        type="win32"
        name="Microsoft.Windows.Common-Controls"
        version="6.0.0.0"
        processorArchitecture="*"
        publicKeyToken="6595b64144ccf1df"
        language="*"
      />
    </dependentAssembly>
  </dependency>
</assembly>
"#;
            let manifest = out_dir.join("app.manifest");
            let rc = out_dir.join("app.rc");
            let obj = out_dir.join("app_manifest.o");
            let _ = std::fs::write(&manifest, MANIFEST_XML);
            let _ = std::fs::write(&rc, "1 24 \"app.manifest\"\n");
            let windres = std::process::Command::new("windres")
                .arg("--input")
                .arg(&rc)
                .arg("--output")
                .arg(&obj)
                .current_dir(&out_dir)
                .output();
            match windres {
                Ok(proc) if proc.status.success() => {
                    println!("cargo:rustc-link-arg-tests={}", obj.display());
                }
                _ => println!(
                    "cargo:warning=windres indisponivel: testes windows-gnu podem falhar no loader (manifest comctl32 v6 ausente)"
                ),
            }

            // (2) Propaga WebView2Loader.dll para o diretorio dos exes de teste.
            if let Some(profile_dir) = out_dir
                .parent()
                .and_then(|p| p.parent())
                .and_then(|p| p.parent())
                .map(std::path::Path::to_path_buf)
            {
                let root_dll = profile_dir.join("WebView2Loader.dll");
                let deps_dir = profile_dir.join("deps");
                if root_dll.is_file() && deps_dir.is_dir() {
                    let _ = std::fs::copy(&root_dll, deps_dir.join("WebView2Loader.dll"));
                }
            }
        }
    }
}
