use std::fmt::Display;

// The failure classes of the .NET reference: InvalidDataException, NotSupportedException, InvalidOperationException, EndOfStreamException and IO errors.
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
