use std::fmt::Display;

use crate::conversion::ConversionLoss;

// The failure classes of the .NET reference: InvalidDataException, NotSupportedException, InvalidOperationException, EndOfStreamException, IO errors, ArgumentException and LossRefusedException.
#[derive(Debug, thiserror::Error)]
pub enum Error {
    #[error("{0}")]
    InvalidData(String),
    #[error("{0}")]
    NotSupported(String),
    #[error("{0}")]
    InvalidOperation(String),
    #[error("Unable to read beyond the end of the stream.")]
    EndOfStream,
    #[error(transparent)]
    Io(#[from] std::io::Error),
    #[error(transparent)]
    Zip(#[from] zip::result::ZipError),
    // ArgumentException: a caller's option names something that does not exist.
    #[error("{0}")]
    InvalidArgument(String),
    #[error("The output cannot hold everything in the input: {}.", listed_losses(.0))]
    LossRefused(Vec<ConversionLoss>),
}

fn listed_losses(losses: &[ConversionLoss]) -> String {
    losses
        .iter()
        .map(|loss| format!("{} ({})", loss.name, loss.count))
        .collect::<Vec<_>>()
        .join(", ")
}

pub type Result<T> = std::result::Result<T, Error>;

pub fn invalid_data(message: impl Display) -> Error {
    Error::InvalidData(message.to_string())
}

pub fn not_supported(message: impl Display) -> Error {
    Error::NotSupported(message.to_string())
}

pub fn invalid_operation(message: impl Display) -> Error {
    Error::InvalidOperation(message.to_string())
}

pub fn invalid_argument(message: impl Display) -> Error {
    Error::InvalidArgument(message.to_string())
}
