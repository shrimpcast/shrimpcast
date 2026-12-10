import { Box, Button, CircularProgress, IconButton, InputAdornment, TextField, Typography } from "@mui/material";
import { useEffect, useState } from "react";
import {
  Add as AddIcon,
  CheckCircleOutline as CheckCircleOutlineIcon,
  HighlightOff as HighlightOffIcon,
} from "@mui/icons-material";
import PollManager from "../../managers/PollManager";
import RenderPollOptions from "./RenderPollOptions";
import ConfirmDialog from "../others/ConfirmDialog";
import ChatActionsManager from "../../managers/ChatActionsManager";
import SignalRManager from "../../managers/SignalRManager";
import { alpha } from "@mui/material/styles";

const PollSx = {
    marginLeft: 1,
    marginRight: 1,
    paddingBottom: 2,
  },
  AddOptionButtonSx = {
    position: "relative",
    left: "2px",
    color: "secondary",
    backgroundColor: "secondary.light",
    borderRadius: "0px",
    borderTopRightRadius: "5px",
    borderBottomRightRadius: "5px",
  },
  TitleBoxSx = {
    display: "flex",
    width: "100%",
    marginTop: 1,
  },
  ThresholdStatusSx = (theme, tone) => ({
    mt: "5px",
    display: "inline-flex",
    alignItems: "center",
    gap: 0.75,
    px: 1.25,
    py: 0.5,
    borderRadius: "5px",
    width: "100%",
    border: `1px solid ${alpha(theme.palette[tone].main, 0.4)}`,
    bgcolor: alpha(theme.palette[tone].main, 0.1),
    color: theme.palette[tone].main,
  }),
  ThresholdStatusTextSx = {
    lineHeight: 1.5,
    fontWeight: 700,
    color: "inherit",
  };

const Poll = (props) => {
  const config = props.configuration,
    { signalR } = props,
    [autoModeThreshold, setAutoModeThreshold] = useState(null),
    [newPollOption, setNewPollOption] = useState(""),
    [showPromptDialog, setShowPromptDialog] = useState(false),
    openConfirmPrompt = () => setShowPromptDialog(true),
    closeConfirmPrompt = () => setShowPromptDialog(false),
    [selectedOption, setSelectedOption] = useState(null),
    [submitting, setSubmitting] = useState(false),
    submitOption = async () => {
      const pollOption = newPollOption.trim();
      if (!pollOption || submitting) return;

      setSubmitting(true);
      const response = await PollManager.NewOption(props.signalR, pollOption);
      if (response > 0) setSelectedOption(response);
      if (response !== undefined) setNewPollOption("");
      setSubmitting(false);
    },
    changeInput = (e) =>
      setNewPollOption(ChatActionsManager.normalizeString(config.stripNonASCIIChars, e.target.value)),
    handleKeys = async (e) => e.key === "Enter" && (await submitOption()),
    removeAllOptions = async () => {
      setSubmitting(true);
      const response = await PollManager.RemoveOption(props.signalR, 0);
      if (response) closeConfirmPrompt();
      setSubmitting(false);
    };

  useEffect(() => {
    setSelectedOption(props.pollOptionId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [props.poll.options]);

  useEffect(() => {
    if (config.isPollAutomaticMode) {
      signalR.on(SignalRManager.events.autoPollThresholdStatus, (status) => setAutoModeThreshold(status));
    } else {
      setAutoModeThreshold(null);
    }
    return () => signalR.off(SignalRManager.events.autoPollThresholdStatus);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [config.isPollAutomaticMode]);

  return (
    <Box sx={PollSx}>
      <Box sx={TitleBoxSx}>
        <Typography sx={{ wordBreak: "break-word" }} color="white" variant="h6">
          {config.pollTitle}
        </Typography>
        {props.isAdmin && (
          <>
            <Button onClick={openConfirmPrompt} size="small" color="error" sx={{ marginLeft: "auto" }}>
              Reset
            </Button>
            {showPromptDialog && (
              <ConfirmDialog
                title="Remove all options?"
                isLoading={submitting}
                confirm={removeAllOptions}
                cancel={closeConfirmPrompt}
              />
            )}
          </>
        )}
      </Box>

      {config.isPollAutomaticMode && autoModeThreshold?.value ? (
        <Box role="status" sx={(theme) => ThresholdStatusSx(theme, autoModeThreshold.passes ? "success" : "error")}>
          {autoModeThreshold.passes ? (
            <CheckCircleOutlineIcon sx={{ fontSize: 16 }} />
          ) : (
            <HighlightOffIcon sx={{ fontSize: 16 }} />
          )}
          <Typography variant="overline" sx={ThresholdStatusTextSx}>
            Automatic threshold
          </Typography>
          <Typography variant="overline" sx={ThresholdStatusTextSx}>
            {autoModeThreshold.value}
          </Typography>
        </Box>
      ) : null}

      <RenderPollOptions selectedOption={selectedOption} setSelectedOption={setSelectedOption} {...props} />
      {(props.isAdmin || (config.acceptNewOptions && !selectedOption)) && (
        <TextField
          InputProps={{
            endAdornment: (
              <InputAdornment position="end">
                <IconButton disabled={submitting} onClick={submitOption} sx={AddOptionButtonSx} edge="end">
                  {submitting ? <CircularProgress size={12} /> : <AddIcon />}
                </IconButton>
              </InputAdornment>
            ),
          }}
          inputProps={{
            maxLength: 250,
          }}
          type="text"
          label={"Add option"}
          color="secondary"
          fullWidth
          size="small"
          onInput={changeInput}
          onKeyDown={handleKeys}
          value={newPollOption}
          sx={{ marginTop: "10px" }}
          disabled={submitting}
        />
      )}
    </Box>
  );
};

export default Poll;
