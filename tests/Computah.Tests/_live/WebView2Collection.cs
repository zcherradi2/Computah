using Xunit;

namespace Computah.Tests;

/// The WebView2 live tests run one at a time and never alongside other tests: live-mode imaginations close when they
/// lose focus, and the Calculator tests take focus.
[CollectionDefinition("webview2", DisableParallelization = true)]
public class WebView2Collection { }
