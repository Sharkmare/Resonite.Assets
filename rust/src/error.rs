use std::fmt::{self, Display};

use crate::conversion::ConversionLoss;

// The failure classes of the .NET reference's exceptions (docs/formats/README.md).
#[derive(Debug)]
pub enum Error {
    InvalidData(String),
    NotSupported(String),
    InvalidOperation(String),
    EndOfStream,
    Io(std::io::Error),
    // ArgumentException: a caller's option names something that does not exist.
    InvalidArgument(String),
    LossRefused(Vec<ConversionLoss>),
}

impl Error {
    // Names where a refused value sits, keeping the kind of the failure.
    pub(crate) fn within(self, place: impl Display) -> Self {
        match self {
            Error::InvalidData(message) => Error::InvalidData(format!("{place}: {message}")),
            Error::NotSupported(message) => Error::NotSupported(format!("{place}: {message}")),
            other => other,
        }
    }
}

impl Display for Error {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::InvalidData(message)
            | Error::NotSupported(message)
            | Error::InvalidOperation(message)
            | Error::InvalidArgument(message) => formatter.write_str(message),
            Error::EndOfStream => {
                formatter.write_str("Unable to read beyond the end of the stream.")
            }
            Error::Io(error) => Display::fmt(error, formatter),
            Error::LossRefused(losses) => write!(
                formatter,
                "The output cannot hold everything in the input: {}.",
                listed_losses(losses)
            ),
        }
    }
}

// An IO error stands in for itself: its message above and its cause here, as nothing wraps it.
impl std::error::Error for Error {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Error::Io(error) => error.source(),
            _ => None,
        }
    }
}

impl From<std::io::Error> for Error {
    fn from(error: std::io::Error) -> Self {
        Error::Io(error)
    }
}

fn listed_losses(losses: &[ConversionLoss]) -> String {
    losses
        .iter()
        .map(|loss| format!("{} ({})", loss.name, loss.count))
        .collect::<Vec<_>>()
        .join(", ")
}

pub type Result<T> = std::result::Result<T, Error>;

// Spells a number the same way in every language's refusal messages.
pub(crate) fn number_words(value: f64) -> String {
    if value.is_nan() {
        "NaN".into()
    } else if value.is_infinite() {
        if value > 0.0 { "infinity" } else { "-infinity" }.into()
    } else {
        value.to_string()
    }
}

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

#[cfg(test)]
mod tests {
    use super::*;
    use std::error::Error as _;

    // The messages mirror the .NET exception texts, so each variant's text is pinned.
    #[test]
    fn each_variant_displays_its_message() {
        assert_eq!("bad bytes", invalid_data("bad bytes").to_string());
        assert_eq!("no codec", not_supported("no codec").to_string());
        assert_eq!("twice", invalid_operation("twice").to_string());
        assert_eq!("no option", invalid_argument("no option").to_string());
        assert_eq!(
            "Unable to read beyond the end of the stream.",
            Error::EndOfStream.to_string()
        );
        let losses = vec![
            ConversionLoss {
                name: "blendshapes".into(),
                count: 3,
            },
            ConversionLoss {
                name: "UV channels".into(),
                count: 1,
            },
        ];
        assert_eq!(
            "The output cannot hold everything in the input: blendshapes (3), UV channels (1).",
            Error::LossRefused(losses).to_string()
        );
    }

    #[derive(Debug)]
    struct Unreadable(std::io::Error);

    impl Display for Unreadable {
        fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
            formatter.write_str("cannot read the package")
        }
    }

    impl std::error::Error for Unreadable {
        fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
            Some(&self.0)
        }
    }

    #[test]
    fn an_io_error_keeps_its_message_and_cause() {
        let root = std::io::Error::other("disk gone");
        let io = std::io::Error::new(std::io::ErrorKind::NotFound, Unreadable(root));
        let error = Error::from(io);
        assert!(matches!(error, Error::Io(_)));
        assert_eq!("cannot read the package", error.to_string());
        assert_eq!("disk gone", error.source().unwrap().to_string());
        assert!(invalid_data("x").source().is_none());
    }
}
