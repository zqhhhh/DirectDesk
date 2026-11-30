#![cfg_attr(windows, windows_subsystem = "windows")]

use std::process::ExitCode;

fn main() -> ExitCode {
    #[cfg(windows)]
    {
        let mode = std::env::args().nth(1).unwrap_or_default();
        if librustdesk::directdesk_engine::run(&mode).is_ok() {
            return ExitCode::SUCCESS;
        }
    }
    ExitCode::FAILURE
}
