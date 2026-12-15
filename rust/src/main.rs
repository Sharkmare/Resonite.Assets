mod cli;

// Readers and writers recurse once per nesting level; conformance/README.md requires 256 levels and the library reads up to 1024, deeper than the default main-thread stack allows in every build.
const WORKER_STACK_BYTES: usize = 256 << 20;

fn main() {
    let arguments: Vec<String> = std::env::args().skip(1).collect();
    let worker = std::thread::Builder::new()
        .stack_size(WORKER_STACK_BYTES)
        .spawn(move || {
            let mut output = std::io::stdout().lock();
            let mut errors = std::io::stderr().lock();
            cli::run(&arguments, &mut output, &mut errors)
        });
    let exit_code = match worker.map(|handle| handle.join()) {
        Ok(Ok(code)) => code,
        Ok(Err(_)) => cli::FAILED,
        Err(error) => {
            eprintln!("{error}");
            cli::FAILED
        }
    };
    std::process::exit(exit_code);
}
