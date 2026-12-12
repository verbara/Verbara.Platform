// RendererEntryPointTests replaces the process's entry assembly and standard error while it runs the renderer's entry
// point, and RenderEndpoint's concurrency gate is static: no two tests in this assembly may run at once.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
