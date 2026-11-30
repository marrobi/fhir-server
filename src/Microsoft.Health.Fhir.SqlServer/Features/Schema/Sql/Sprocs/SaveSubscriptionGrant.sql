--DROP PROCEDURE dbo.SaveSubscriptionGrant
GO
-- Stores the activation grant of a subscription. A different content hash clears the activation watermark, so the
-- subscription is not matched again until it completes a new handshake. Pending events matched under the previous content
-- (filters, endpoint, authorization) are marked not authorized, so they are never sent under the new content. With
-- @RetirePending = 1 they are also marked when the content is unchanged, because the new grant authorizes differently, and
-- Subscriptions.ActivationVersion is incremented, so the event pump does not commit events it matched with the earlier grant.
-- Every API write resets the contact back-off, so a client that fixes its endpoint gets a handshake straight away.
-- @ResourceVersion is the subscription resource version the grant was captured for. A grant for an older version than the one
-- already stored is ignored, so concurrent writes leave the grant of the latest version.
CREATE PROCEDURE dbo.SaveSubscriptionGrant @SubscriptionId varchar(128), @ContentHash varchar(64), @GrantJson nvarchar(max), @ResourceVersion int = NULL, @RetirePending bit = 0
AS
set nocount on
set xact_abort on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(200) = 'S='+isnull(@SubscriptionId,'NULL')+' V='+isnull(convert(varchar,@ResourceVersion),'NULL')
       ,@st datetime = getUTCdate()
       ,@PreviousHash varchar(64)
       ,@StoredVersion int
       ,@Rows int = 0
       ,@Batch int

BEGIN TRY
  IF @ResourceVersion IS NOT NULL AND EXISTS (SELECT * FROM dbo.SubscriptionStates WHERE SubscriptionId = @SubscriptionId AND GrantResourceVersion > @ResourceVersion)
  BEGIN
    EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Text='Superseded'
    RETURN
  END

  -- The content was already changed by the API write, so events matched under the previous content must not be sent. A large
  -- backlog is retired first, in batches below the lock escalation threshold, so the event pump and other subscriptions keep
  -- running. The hash is checked again under the lock below.
  IF @RetirePending = 1 OR isnull((SELECT ContentHash FROM dbo.SubscriptionStates WHERE SubscriptionId = @SubscriptionId), '') <> @ContentHash
    WHILE 1 = 1
    BEGIN
      UPDATE TOP (4000) dbo.SubscriptionEvents SET Status = 3, StatusDate = getUTCdate() WHERE SubscriptionId = @SubscriptionId AND Status = 0
      SET @Batch = @@rowcount
      IF @Batch = 0 BREAK
      SET @Rows += @Batch
    END

  BEGIN TRANSACTION

  -- The counter is locked first, in the same order as EnqueueSubscriptionEvents (counter, state, events), to avoid deadlocks.
  IF @RetirePending = 1
  BEGIN
    UPDATE dbo.Parameters WITH (UPDLOCK, HOLDLOCK) SET Bigint = isnull(Bigint, 0) + 1, UpdatedDate = getUTCdate() WHERE Id = 'Subscriptions.ActivationVersion'
    IF @@rowcount = 0
      INSERT INTO dbo.Parameters (Id, Bigint, UpdatedDate) SELECT 'Subscriptions.ActivationVersion', 1, getUTCdate()
  END

  -- Lock the state row before the events, in the same order as EnqueueSubscriptionEvents, to avoid deadlocks.
  SELECT @PreviousHash = ContentHash, @StoredVersion = GrantResourceVersion FROM dbo.SubscriptionStates WITH (UPDLOCK, HOLDLOCK) WHERE SubscriptionId = @SubscriptionId

  -- A newer write may have stored its grant while the batches ran.
  IF @ResourceVersion IS NOT NULL AND @StoredVersion > @ResourceVersion
  BEGIN
    COMMIT TRANSACTION
    EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows,@Text='Superseded'
    RETURN
  END

  -- Only events enqueued while the batches ran remain.
  IF @RetirePending = 1 OR isnull(@PreviousHash, '') <> @ContentHash
  BEGIN
    UPDATE dbo.SubscriptionEvents
      SET Status = 3
         ,StatusDate = getUTCdate()
      WHERE SubscriptionId = @SubscriptionId
        AND Status = 0
    SET @Rows += @@rowcount
  END

  UPDATE dbo.SubscriptionStates WITH (UPDLOCK, HOLDLOCK)
    SET ActivationTransactionId = CASE WHEN ContentHash = @ContentHash THEN ActivationTransactionId ELSE NULL END
       ,ContentHash = @ContentHash
       ,GrantJson = @GrantJson
       ,GrantResourceVersion = isnull(@ResourceVersion, GrantResourceVersion)
       ,ContactFailures = 0
       ,NextContactDate = NULL
       ,UpdatedDate = getUTCdate()
    WHERE SubscriptionId = @SubscriptionId

  IF @@rowcount = 0
    INSERT INTO dbo.SubscriptionStates (SubscriptionId, ContentHash, GrantJson, GrantResourceVersion) SELECT @SubscriptionId, @ContentHash, @GrantJson, @ResourceVersion

  COMMIT TRANSACTION

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF @@trancount > 0 ROLLBACK TRANSACTION
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
