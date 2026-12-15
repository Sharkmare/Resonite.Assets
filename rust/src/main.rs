mod cli;

// Readers recurse per nesting level, and 1024 levels overflow the default main-thread stack.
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
